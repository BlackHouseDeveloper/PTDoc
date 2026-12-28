using System.Collections.Immutable;
using PTDoc.Application.Outcomes;

namespace PTDoc.UI.Components.Intake.Models;

/// <summary>Apply only the edited field, even if the rendered form predates the last edit.</summary>
public sealed record PatientOutcomeEdit(string InstrumentId, string DefinitionVersion,
    bool? Selected = null, OutcomeAnswer? Answer = null)
{
    public IntakePatientOutcomes Apply(IntakePatientOutcomes current)
    {
        var definition = current.Choices.FirstOrDefault(c => c.Definition.InstrumentId == InstrumentId &&
            c.Definition.Version == DefinitionVersion)?.Definition;
        if (definition is null) return current;

        var response = current.Responses.FirstOrDefault(r => r.InstrumentId == InstrumentId &&
            r.DefinitionVersion == DefinitionVersion);
        if (Selected is bool selected)
        {
            response = (response ?? new PatientOutcomeResponse(InstrumentId, DefinitionVersion, []))
                with
            { Selected = selected, Result = null };
        }
        else if (Answer is { } answer && response is { Selected: true } &&
            definition.Items.Any(item => item.Id == answer.ItemId))
        {
            var answers = response.Answers.IsDefault ? ImmutableArray<OutcomeAnswer>.Empty : response.Answers;
            response = response with
            {
                Answers = answers.Where(a => a.ItemId != answer.ItemId).Append(answer).ToImmutableArray(),
                Result = null
            };
        }
        else return current;

        return new IntakePatientOutcomes
        {
            Version = current.Version,
            SelectionPolicy = current.SelectionPolicy,
            RecordedRegions = current.RecordedRegions.ToList(),
            Choices = current.Choices.ToList(),
            Responses = current.Responses.Where(r => r.InstrumentId != InstrumentId ||
                r.DefinitionVersion != DefinitionVersion).Append(response).ToList()
        };
    }
}
