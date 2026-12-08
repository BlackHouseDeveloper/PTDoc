using Microsoft.EntityFrameworkCore.Migrations;

namespace PTDoc.Infrastructure.Data.Migrations;

/// <summary>Imports chart limits once, when the normalized columns first become available.</summary>
public static class PolicyVisitLimitBackfill
{
    public static void Apply(MigrationBuilder migration)
    {
        var postgres = migration.ActiveProvider == "Npgsql.EntityFrameworkCore.PostgreSQL";
        var sqlServer = migration.ActiveProvider == "Microsoft.EntityFrameworkCore.SqlServer";
        string chartFields, parsedAmount, version;
        if (postgres)
        {
            version = "CURRENT_TIMESTAMP";
            // A malformed legacy document must not abort the upgrade for other patients.
            migration.Sql("""
                CREATE FUNCTION pg_temp.ptdoc_payer_object(doc text) RETURNS jsonb
                LANGUAGE plpgsql AS $$
                DECLARE parsed jsonb;
                BEGIN
                    parsed := doc::jsonb;
                    RETURN CASE WHEN jsonb_typeof(parsed) = 'object' THEN parsed ELSE '{}'::jsonb END;
                EXCEPTION WHEN data_exception THEN RETURN '{}'::jsonb;
                END;
                $$;
                """);
            chartFields = """
                SELECT p."Id", p."ClinicId", lower(f.key) AS attr, nullif(trim(f.value #>> '{}'), '') AS val,
                       CASE WHEN jsonb_typeof(f.value) IN ('string', 'null') THEN 0 ELSE 1 END AS invalid
                FROM "Patients" p CROSS JOIN LATERAL jsonb_each(pg_temp.ptdoc_payer_object(p."PayerInfoJson")) f
                """;
            parsedAmount = """CASE WHEN amount ~ '^0*([0-9]{1,16}([.][0-9]{0,2})?|[.][0-9]{1,2})$' THEN CAST(amount AS numeric(18,2)) END""";
        }
        else if (sqlServer)
        {
            version = "SYSUTCDATETIME()";
            chartFields = """
                SELECT p."Id", p."ClinicId", lower(f.[key]) AS attr, nullif(trim(f.value), '') AS val,
                       CASE WHEN f.type IN (0, 1) THEN 0 ELSE 1 END AS invalid
                FROM "Patients" p CROSS APPLY OPENJSON(CASE WHEN ISJSON(p."PayerInfoJson") = 1 THEN p."PayerInfoJson" ELSE N'{}' END) f
                """;
            parsedAmount = """
                CASE WHEN amount COLLATE Latin1_General_100_BIN2 NOT LIKE '%[^0-9.]%' AND amount LIKE '%[0-9]%'
                          AND (CHARINDEX('.', amount) = 0 OR LEN(amount) - CHARINDEX('.', amount) <= 2)
                     THEN TRY_CONVERT(decimal(18,2), amount) END
                """;
        }
        else
        {
            version = """rtrim(rtrim(strftime('%Y-%m-%d %H:%M:%f','now'),'0'),'.')""";
            chartFields = """
                SELECT p."Id", p."ClinicId", lower(f.key) AS attr, nullif(trim(f.value), '') AS val,
                       CASE WHEN f.type IN ('text', 'null') THEN 0 ELSE 1 END AS invalid
                FROM "Patients" p JOIN json_each(CASE WHEN json_valid(p."PayerInfoJson") THEN p."PayerInfoJson" ELSE '{}' END) f
                """;
            // SQLite stores EF decimals as text. Avoid rounding an exact value through REAL.
            parsedAmount = """
                CASE WHEN amount NOT GLOB '*[^0-9.]*' AND amount GLOB '*[0-9]*' AND amount NOT GLOB '*.*.*'
                          AND length(ltrim(CASE WHEN instr(amount,'.') = 0 THEN amount ELSE substr(amount,1,instr(amount,'.')-1) END,'0')) <= 16
                          AND (instr(amount,'.') = 0 OR length(amount) - instr(amount,'.') <= 2)
                     THEN amount END
                """;
        }

        var assignments = $"""
            "TotalVisitLimit" = m.limit_amount, "VisitLimitType" = m.unit, "LastModifiedUtc" = {version}
            """;
        var update = sqlServer
            ? $"""UPDATE p SET {assignments} FROM "PatientInsurancePolicies" p JOIN matches m ON p."Id" = m."Id" WHERE"""
            : $"""UPDATE "PatientInsurancePolicies" AS p SET {assignments} FROM matches m WHERE p."Id" = m."Id" AND""";
        var unit = sqlServer ? "l.unit COLLATE Latin1_General_100_BIN2" : "l.unit";
        var statement = $"""
            WITH chart_fields AS (
                {chartFields}
            ), legacy AS (
                SELECT "Id", "ClinicId",
                       MAX(CASE WHEN attr = 'insurancecompanyname' THEN val END) AS carrier,
                       MAX(CASE WHEN attr = 'memberidpolicynumber' THEN val END) AS member_id,
                       MAX(CASE WHEN attr = 'memberorpolicynumber' THEN val END) AS member_alias,
                       MAX(CASE WHEN attr = 'groupnumber' THEN val END) AS group_no,
                       MAX(CASE WHEN attr = 'payertype' THEN val END) AS payer_type,
                       MAX(CASE WHEN attr = 'providertype' THEN val END) AS provider_type,
                       MAX(CASE WHEN attr = 'totalvisitlimit' THEN val END) AS amount,
                       MAX(CASE WHEN attr = 'visitlimittype' THEN val END) AS unit
                FROM chart_fields
                WHERE attr IN ('insurancecompanyname','memberidpolicynumber','memberorpolicynumber','groupnumber','payertype','providertype','totalvisitlimit','visitlimittype')
                GROUP BY "Id", "ClinicId"
                HAVING MAX(invalid) = 0 AND COUNT(*) = COUNT(DISTINCT attr)
            ), matches AS (
                SELECT p."Id", l.amount, l.unit, {parsedAmount} AS limit_amount,
                       COUNT(*) OVER (PARTITION BY l."Id") AS match_count
                FROM legacy l JOIN "PatientInsurancePolicies" p ON l."Id" = p."PatientId"
                    AND (l."ClinicId" = p."ClinicId" OR (l."ClinicId" IS NULL AND p."ClinicId" IS NULL))
                    AND (l.carrier IS NULL OR lower(l.carrier) = lower(trim(p."CarrierDisplayName")))
                    AND (l.member_id IS NULL OR lower(l.member_id) = lower(trim(p."MemberOrPolicyNumber")))
                    AND (l.member_alias IS NULL OR lower(l.member_alias) = lower(trim(p."MemberOrPolicyNumber")))
                    AND (l.group_no IS NULL OR lower(l.group_no) = lower(trim(p."GroupNumber")))
                WHERE (COALESCE(l.carrier, l.member_id, l.member_alias, l.group_no) IS NOT NULL
                       OR (lower(COALESCE(l.payer_type, l.provider_type)) IN ('self pay','self_pay','self-pay') AND p."PayerType" = 6))
                    AND (l.amount IS NOT NULL OR l.unit IS NOT NULL)
                    AND (l.unit IS NULL OR {unit} IN ('visits','units','combined','none','unknown'))
            )
            {update} m.match_count = 1 AND (m.amount IS NULL OR m.limit_amount IS NOT NULL)
                AND p."CoveragePriority" = 0 AND p."Status" = 0 AND p."IsArchived" = {(postgres ? "FALSE" : "0")}
                AND p."TotalVisitLimit" IS NULL AND p."VisitLimitType" IS NULL;
            """;
        // Defer compilation until after the new columns exist in an idempotent SQL Server script.
        migration.Sql(sqlServer ? "EXEC(N'" + statement.Replace("'", "''") + "');" : statement);
        if (postgres) migration.Sql("DROP FUNCTION pg_temp.ptdoc_payer_object(text);");
    }
}
