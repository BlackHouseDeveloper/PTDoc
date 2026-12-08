using PTDoc.Application.Intake;

namespace PTDoc.Application.Services;

public sealed class IntakeResponseDraft
{
    public Guid? IntakeId { get; set; }
    public Guid? PatientId { get; set; }

    public Guid? EncounterNoteId { get; set; }
    public string? QuestionnaireDefinitionId { get; set; }
    public IntakeVisitQuestionnaire? VisitQuestionnaire { get; set; }
    public PTDoc.Application.Outcomes.IntakePatientOutcomes? PatientOutcomes { get; set; }
    public bool EncounterIsReEvaluation { get; set; }

    public IntakeProfilePrefill? ProfilePrefill { get; set; }
    public IntakeProfilePrefill? PrefilledDemographics { get; set; }
    public bool OmitPrimaryPolicy { get; set; }
    public bool OmitSecondaryPolicy { get; set; }
    public IntakeProfileUpdate? ProfileUpdate { get; set; }
    public Guid? ProfileSourceRevision { get; set; }
    public string? PrefilledPrimaryVisitLimitType { get; set; }
    public bool PrimaryVisitLimitCleared { get; set; }
    public Guid? PrefilledPrimaryPolicyId { get; set; }
    public Guid? PrefilledSecondaryPolicyId { get; set; }
    public DateTime? PrefilledPrimaryPolicyModifiedUtc { get; set; }
    public DateTime? PrefilledSecondaryPolicyModifiedUtc { get; set; }
    public string? PrefilledPrimaryLegacyPayerFingerprint { get; set; }
    public string? PrefilledSecondaryLegacyPayerFingerprint { get; set; }
    public DateTime? ProfilePrefillSourceModifiedUtc { get; set; }
    public int IntakeFlowVersion { get; set; }
    public int CurrentStep { get; set; }
    public IntakeConsentPacket? ConsentPacket { get; set; }
    public bool HipaaAcknowledged { get; set; }
    public bool ConsentToTreatAcknowledged { get; set; }
    public bool TermsOfServiceAccepted { get; set; }
    public bool AccuracyConfirmed { get; set; }
    public bool RevokeHipaaPrivacyNotice { get; set; }
    public bool RevokeTreatmentConsent { get; set; }
    public bool RevokeMarketingCommunications { get; set; }
    public bool RevokePhiRelease { get; set; }
    public bool AllowPhoneCalls { get; set; } = true;
    public bool AllowTextMessages { get; set; } = true;
    public bool AllowEmailMessages { get; set; } = true;
    public bool DryNeedlingEligible { get; set; } = true;
    public bool PelvicFloorTherapyEligible { get; set; }
    public bool PhiReleaseAuthorized { get; set; } = true;
    public bool BillingConsentAuthorized { get; set; } = true;

    public string? FullName { get; set; }
    public DateTime? DateOfBirth { get; set; }
    public string? SexAtBirth { get; set; }
    public string? EmailAddress { get; set; }
    public string? PhoneNumber { get; set; }
    public string? AddressLine1 { get; set; }
    public string? AddressLine2 { get; set; }
    public string? City { get; set; }
    public string? StateOrProvince { get; set; }
    public string? PostalCode { get; set; }
    public string? EmergencyContactName { get; set; }
    public string? EmergencyContactPhone { get; set; }

    public string? PrimaryDoctorName { get; set; }
    public string? PrimaryDoctorPhone { get; set; }
    public string? ReferringDoctorName { get; set; }
    public string? ReferringDoctorNpi { get; set; }
    public string? ReferringDoctorPhone { get; set; }

    public string? InsuranceCompanyName { get; set; }
    public string? MemberOrPolicyNumber { get; set; }
    public string? GroupNumber { get; set; }
    public string? PayerType { get; set; }
    public string? InsuranceCoverageType { get; set; }
    public string? SecondaryInsuranceCompanyName { get; set; }
    public string? SecondaryMemberOrPolicyNumber { get; set; }
    public string? SecondaryGroupNumber { get; set; }
    public string? AdjusterName { get; set; }
    public string? AdjusterPhone { get; set; }
    public string? AdjusterEmail { get; set; }
    public string? AdjusterFax { get; set; }
    public string? AuthorizationType { get; set; }
    public string? AuthorizationNumber { get; set; }
    public string? AuthorizationStatus { get; set; }
    public string? DateAuthorizationReceived { get; set; }
    public string? AuthorizationStartDate { get; set; }
    public string? AuthorizationEndDate { get; set; }
    public string? NumberOfVisitsOrUnitsAuthorized { get; set; }
    public string? TotalVisitLimit { get; set; }
    public string? VisitsUsed { get; set; }
    public string? VisitLimitPeriod { get; set; }
    public string? ReAuthorizationDueDate { get; set; }
    public string? VisitAlertThreshold { get; set; }
    public string? AuthorizationNotes { get; set; }
    public string? NotesComments { get; set; }

    public bool HasCurrentMedications { get; set; }
    public bool HasOtherMedicalConditions { get; set; }
    public bool UsesAssistiveDevices { get; set; }
    public bool HasPreviousSurgeriesOrInjuries { get; set; }
    public string? MedicalHistoryNotes { get; set; }
    public string? CurrentLevelOfFunction { get; set; }
    public string? FunctionalLimitations { get; set; }

    public string? SelectedBodyRegion { get; set; }
    public int? PainSeverityScore { get; set; }
    public Dictionary<string, object> PainDetailDrafts { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public IntakeStructuredDataDto? StructuredData { get; set; }
    public HashSet<string> SelectedComorbidities { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> SelectedAssistiveDevices { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> SelectedLivingSituations { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> SelectedHouseLayoutOptions { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> RecommendedOutcomeMeasures { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<AssignedOutcomeMeasureDraft> AssignedOutcomeMeasures { get; set; } = new();
    public List<InitialOutcomeMeasureReportDraft> InitialOutcomeMeasureReports { get; set; } = new();

    public bool PainSeverityProvided { get; set; }
    public bool IsSubmitted { get; set; }
    public bool IsLocked { get; set; }
    public DateTime? SubmittedAt { get; set; }
    public DateTime? ReviewedAtUtc { get; set; }
    public Guid? ReviewedByUserId { get; set; }
    public DateTime? LastModifiedUtc { get; set; }
}

public sealed class AssignedOutcomeMeasureDraft
{
    public string? BodyPartId { get; set; }
    public string? BodyPartLabel { get; set; }
    public string? CanonicalBodyPart { get; set; }
    public string? Laterality { get; set; }
    public string? MeasureAbbreviation { get; set; }
    public string? MeasureFullName { get; set; }
    public string? ReferenceVersion { get; set; }
    public bool IsPrimary { get; set; } = true;
    public bool RequiresClinicalConfirmation { get; set; }
}

public sealed class InitialOutcomeMeasureReportDraft
{
    public string? AssignedMeasureAbbreviation { get; set; }
    public string? PatientEnteredMeasureName { get; set; }
    public string? ScoreText { get; set; }
    public DateTime? CompletedDate { get; set; }
    public string? Notes { get; set; }
    public bool Skipped { get; set; }
}
