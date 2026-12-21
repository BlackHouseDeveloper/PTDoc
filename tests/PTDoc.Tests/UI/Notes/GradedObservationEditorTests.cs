using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using PTDoc.Application.Notes.Workspace;
using PTDoc.Application.ReferenceData;
using PTDoc.Core.Models;
using PTDoc.Infrastructure.ReferenceData;
using PTDoc.UI.Components.Notes.Models;
using PTDoc.UI.Components.Notes.Workspace;
using PTDoc.UI.Services;
using Xunit;

namespace PTDoc.Tests.UI.Notes;

[Trait("Category", "CoreCi")]
public sealed class GradedObservationEditorTests : TestContext
{
    [Fact]
    public void SeededMmtStartsEmptyAndKeepsItsGradeAfterRemovingRomAndOneJointSide()
    {
        Services.AddLogging();
        Services.AddSingleton(Mock.Of<INoteWorkspaceService>());
        Services.AddSingleton<IIntakeReferenceDataCatalogService, IntakeReferenceDataCatalogService>();
        var original = new ObjectiveVm
        {
            SelectedBodyPart = "Knee",
            Metrics = [Rom(RomMotionMode.Active), Rom(RomMotionMode.Passive)]
        };
        var saved = original;
        var cut = RenderComponent<ObjectiveTab>(p => p.Add(c => c.Vm, original)
            .Add(c => c.AllowOutcomeAuthoring, false).Add(c => c.VmChanged, vm => { saved = vm; }));
        const string mmt = "[data-testid='objective-mmt-section']";
        const string joint = "[data-testid='objective-joint-mobility-section']";
        Assert.Single(cut.FindAll(mmt + " fieldset"));
        var grade = GradedObservations.Grades(MetricType.MMT)[9];
        Assert.DoesNotContain(GradedObservations.Grades(MetricType.JointMobility)[3], cut.Find(mmt).TextContent);
        Assert.Equal("", cut.FindAll(mmt + " select")[1].GetAttribute("value"));
        cut.FindAll(mmt + " select")[1].Change(grade);
        Assert.Equal(2, original.Metrics.Count);
        Assert.Equal("105", original.Metrics[0].Value);
        Assert.Empty(cut.FindAll(mmt + " fieldset button"));
        cut.FindAll("[data-testid='objective-rom-row'] button").First().Click();
        Assert.Empty(cut.FindAll(mmt + " fieldset button"));
        cut.FindAll("[data-testid='objective-rom-row'] button").Single().Click();
        cut.Find(joint + " button").Click();
        Assert.DoesNotContain(grade, cut.Find(joint).TextContent);
        Assert.Equal(2, cut.FindAll(joint + " fieldset").Count);
        Assert.Equal(new[] { "Knee — Joint mobility (Left)", "Knee — Joint mobility (Right)" },
            cut.FindAll(joint + " legend").Select(node => node.TextContent.Trim()));
        cut.FindAll(joint + " fieldset button").First().Click();
        Assert.Equal("Right", Assert.Single(saved.Metrics, row => row.MetricType == MetricType.JointMobility).Side);
        Assert.Equal(grade, Assert.Single(saved.Metrics, row => row.MetricType == MetricType.MMT).Value);

        cut.Find(mmt + " fieldset button").Click();
        Assert.DoesNotContain(saved.Metrics, row => row.MetricType == MetricType.MMT);
        Assert.Single(saved.Metrics, row => row.MetricType == MetricType.JointMobility);

        static ObjectiveMetricRowEntry Rom(RomMotionMode mode) => new()
        {
            BodyPart = "Knee",
            MetricType = MetricType.ROM,
            MovementId = "knee:flexion",
            Name = "Flexion",
            Side = "Left",
            MotionMode = mode,
            Unit = "degrees",
            Value = "105",
            NormValue = "reference"
        };
    }

    [Fact]
    public void QueuedStrengthRemovalRechecksRomInTheCurrentSnapshot()
    {
        var strength = new ObjectiveMetricRowEntry { MetricType = MetricType.MMT, BodyPart = "Knee", Side = "Left", MovementId = "knee:flexion" };
        var rows = new List<ObjectiveMetricRowEntry> { strength };
        Action<List<ObjectiveMetricRowEntry>>? queued = null;
        var cut = RenderComponent<GradedObservationEditor>(p => p.Add(c => c.Rows, rows)
            .Add(c => c.EditRows, edit => { queued = edit; }));
        Assert.Equal("Knee — knee:flexion (Left)", cut.Find("[data-testid='objective-mmt-section'] legend").TextContent.Trim());
        cut.Find("[data-testid='objective-mmt-section'] fieldset button").Click();
        rows.Add(new() { MetricType = MetricType.ROM, BodyPart = "Knee", Side = "Left", MovementId = "knee:flexion", MotionMode = RomMotionMode.Passive });
        Assert.NotNull(queued);
        queued(rows);
        Assert.Contains(strength, rows);
    }

    [Fact]
    public void AuthoredOtherEditsAndRemovalLeaveBothKindsOfHistoryReadOnly()
    {
        var authored = new ObjectiveMetricRowEntry { MetricType = MetricType.Other, IsAuthoredOther = true, Name = "Time", Value = "12", Unit = "s" };
        var rows = new List<ObjectiveMetricRowEntry>
        {
            new() { MetricType = MetricType.MMT, IsLegacyMmt = true, MovementId = "knee:flexion", Value = "legacy scale" },
            new() { MetricType = MetricType.Other, Name = "Time", Value = "archived" },
            authored
        };
        var cut = RenderComponent<GradedObservationEditor>(p => p.Add(c => c.Rows, rows).Add(c => c.EditRows, edit => edit(rows)));
        const string other = "[data-testid='objective-other-measurements']";
        const string history = "[data-testid='objective-legacy-grades']";
        Assert.Empty(cut.FindAll("[data-testid='objective-mmt-section'] fieldset"));
        Assert.Contains("legacy scale", cut.Find(history).TextContent);
        Assert.Empty(cut.Find(history).QuerySelectorAll("input, select, button"));
        cut.FindAll(other + " input")[0].Input("Timed task");
        cut.FindAll(other + " input")[1].Input("10");
        cut.FindAll(other + " input")[2].Input("11");
        Assert.Equal(("Timed task", "10", "11", "s"), (authored.Name, authored.PreviousValue, authored.Value, authored.Unit));
        cut.SetParametersAndRender(p => p.Add(c => c.IsReadOnly, true));
        Assert.Empty(cut.FindAll(other + " button"));
        Assert.All(cut.FindAll(other + " input"), input => Assert.True(input.HasAttribute("disabled")));
        var queued = new List<Action<List<ObjectiveMetricRowEntry>>>();
        cut.SetParametersAndRender(p => p.Add(c => c.IsReadOnly, false).Add(c => c.EditRows, edit => queued.Add(edit)));
        cut.FindAll(other + " input")[2].Input("late");
        cut.Find(other + " button").Click();
        Assert.Equal(2, queued.Count);
        queued[1](rows);
        queued[0](rows);
        Assert.Equal("11", authored.Value);
        Assert.Equal(new[] { "legacy scale", "archived" }, rows.Select(row => row.Value));
    }

    [Fact]
    public void QueuedJointEditIgnoresRemovedAssessment()
    {
        var rows = new List<ObjectiveMetricRowEntry>
        {
            new() { MetricType = MetricType.JointMobility, MovementId = "joint:1", Name = "First" },
            new() { MetricType = MetricType.JointMobility, MovementId = "joint:2", Name = "Second" }
        };
        var queued = new List<Action<List<ObjectiveMetricRowEntry>>>();
        var cut = RenderComponent<GradedObservationEditor>(p => p.Add(c => c.Rows, rows)
            .Add(c => c.EditRows, edit => queued.Add(edit)));
        const string first = "[data-testid='objective-joint-mobility-section'] fieldset:first-of-type";
        cut.Find(first + " input").Input("Late edit");
        cut.Find(first + " button").Click();

        Assert.Equal(2, queued.Count);
        queued[1](rows); // Apply removal before delivering the queued name change.
        queued[0](rows);
        Assert.Equal("Second", Assert.Single(rows).Name);
    }

    [Fact]
    public void SpineJointIsUnsidedAndSignedHistoricalEntriesRemainReadOnly()
    {
        var rows = new List<ObjectiveMetricRowEntry>();
        var cut = RenderComponent<GradedObservationEditor>(p => p.Add(c => c.Region, BodyPart.Cervical)
            .Add(c => c.Rows, rows).Add(c => c.EditRows, edit => edit(rows)));
        cut.Find("[data-testid='objective-joint-mobility-section'] button").Click();
        Assert.Null(Assert.Single(rows).Side);
        rows.Add(new() { MetricType = MetricType.Other, Value = "ambiguous", Name = "old" });
        rows.Add(new() { MetricType = MetricType.MMT, Value = "4/5", Name = "old strength" });
        cut.SetParametersAndRender(p => p.Add(c => c.IsReadOnly, true).Add(c => c.Rows, rows));
        Assert.Equal(2, cut.FindAll("[data-testid='objective-legacy-grades'] fieldset").Count);
        Assert.Contains("ambiguous", cut.Markup);
        Assert.Contains("4/5", cut.Markup);
        Assert.Empty(cut.FindAll("fieldset button"));
        Assert.All(cut.FindAll("button, select, input"), control => Assert.True(control.HasAttribute("disabled")));
    }
}
