using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace PTDoc.Infrastructure.Data.Migrations;

[DbContext(typeof(ApplicationDbContext))]
[Migration("20261223010000_NormalizeVisitTypeIds")]
public sealed class NormalizeVisitTypeIds : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // The settings backfill generated lowercase text. Microsoft.Data.Sqlite binds
        // Guid parameters as uppercase text, and SQLite compares these keys by case.
        // Defer the composite foreign key until both sides have changed in this transaction.
        migrationBuilder.Sql("""
            PRAGMA defer_foreign_keys = ON;

            UPDATE "VisitTypes"
            SET "Id" = upper("Id")
            WHERE "Id" <> upper("Id");

            UPDATE "Appointments"
            SET "VisitTypeId" = upper("VisitTypeId")
            WHERE "VisitTypeId" <> upper("VisitTypeId");
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // The older schema accepts the same GUIDs. Keep their canonical spelling
        // because the original casing cannot be recovered for mixed catalogs.
    }
}
