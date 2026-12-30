using NUnit.Framework;
using YARG.Core.Chart;
using YARG.Core.Game;

namespace YARG.Core.UnitTests.Chart;

public class VocalChartSelectionTests
{
    [TestCase(VocalChartSelection.Solo, false, new[] { 0 })]
    [TestCase(VocalChartSelection.Harmonies, true, new[] { 0, 1, 2 })]
    [TestCase(VocalChartSelection.Harm1, true, new[] { 0 })]
    [TestCase(VocalChartSelection.Harm2, true, new[] { 1 })]
    [TestCase(VocalChartSelection.Harm3, true, new[] { 2 })]
    public void PreparesOnlyRequestedOriginalParts(VocalChartSelection selection, bool harmony, int[] expectedIndices)
    {
        var chart = ChartWithParts();
        var parts = VocalChartSelector.PrepareParts(chart, selection, new YargProfile());

        Assert.That(parts, Has.Count.EqualTo(harmony ? 3 : 1));
        Assert.That(parts.Select((part, index) => (part, index))
            .Where(entry => !entry.part.IsEmpty).Select(entry => entry.index), Is.EqualTo(expectedIndices));
        foreach (int index in expectedIndices)
        {
            Assert.That(parts[index].NotePhrases[0].PhraseParentNote.ChildNotes[0].HarmonyPart, Is.EqualTo(index));
        }
    }

    [Test]
    public void SparseHarmonyWinsOverSoloAndFallbackIsOneWay()
    {
        var chart = ChartWithParts();
        chart.Harmony.Parts[0].NotePhrases.Clear();
        chart.Harmony.Parts[1].NotePhrases.Clear();

        Assert.That(VocalChartSelector.TryResolve(chart, VocalChartSelection.Harmonies, out var effective), Is.True);
        Assert.That(effective, Is.EqualTo(VocalChartSelection.Harmonies));
        Assert.That(VocalChartSelector.TryResolve(chart, VocalChartSelection.Harm2, out _), Is.False);

        chart.Harmony.Parts[2].NotePhrases.Clear();
        Assert.That(VocalChartSelector.TryResolve(chart, VocalChartSelection.Harmonies, out effective), Is.True);
        Assert.That(effective, Is.EqualTo(VocalChartSelection.Solo));

        chart.Harmony.Parts[2] = Part(true, 2);
        chart.Vocals.Parts.Clear();
        Assert.That(VocalChartSelector.TryResolve(chart, VocalChartSelection.Solo, out _), Is.False);
        Assert.Throws<InvalidOperationException>(() =>
            VocalChartSelector.PrepareParts(chart, VocalChartSelection.Solo, new YargProfile()));
    }

    [Test]
    public void GameplayResolutionAllowsSoloFallbackToFirstPopulatedHarmonyPart()
    {
        var chart = ChartWithParts();
        chart.Vocals.Parts.Clear();

        Assert.That(VocalChartSelector.TryResolveForGameplay(
            chart, VocalChartSelection.Solo, out var resolvedRequest, out var effective), Is.True);
        Assert.That(resolvedRequest, Is.EqualTo(VocalChartSelection.Harm1));
        Assert.That(effective, Is.EqualTo(VocalChartSelection.Harm1));

        chart.Harmony.Parts[0].NotePhrases.Clear();
        Assert.That(VocalChartSelector.TryResolveForGameplay(
            chart, VocalChartSelection.Solo, out resolvedRequest, out effective), Is.True);
        Assert.That(resolvedRequest, Is.EqualTo(VocalChartSelection.Harm2));
        Assert.That(effective, Is.EqualTo(VocalChartSelection.Harm2));

        // When PART VOCALS exists, Solo stays Solo even when HARM1..3 also exist
        chart.Vocals.Parts.Add(Part(false, 0));
        Assert.That(VocalChartSelector.TryResolveForGameplay(
            chart, VocalChartSelection.Solo, out resolvedRequest, out effective), Is.True);
        Assert.That(resolvedRequest, Is.EqualTo(VocalChartSelection.Solo));
        Assert.That(effective, Is.EqualTo(VocalChartSelection.Solo));
    }

    [Test]
    public void FixedPartCopiesExcludeOtherLyricsAndKeepSessionsIndependent()
    {
        var chart = ChartWithParts();
        chart.Harmony.Parts[1].MergedStaticLyricPhrases.Add(chart.Harmony.Parts[2].StaticLyricPhrases[0].Clone());
        var modifiedProfile = new YargProfile();
        modifiedProfile.AddSingleModifier(Modifier.UnpitchedOnly);

        var modified = VocalChartSelector.PrepareParts(chart, VocalChartSelection.Harm2, modifiedProfile);
        var unmodified = VocalChartSelector.PrepareParts(chart, VocalChartSelection.Harm2, new YargProfile());
        using (Assert.EnterMultipleScope())
        {
            foreach (int excluded in new[] { 0, 2 })
            {
                Assert.That(modified[excluded].NotePhrases, Is.Empty);
                Assert.That(modified[excluded].OtherPhrases, Is.Empty);
                Assert.That(modified[excluded].TextEvents, Is.Empty);
                Assert.That(modified[excluded].StaticLyricPhrases, Is.Empty);
                Assert.That(modified[excluded].MergedStaticLyricPhrases, Is.Empty);
            }
            Assert.That(modified[1].MergedStaticLyricPhrases, Is.Empty);
            Assert.That(modified[1].StaticLyricPhrases, Has.Count.EqualTo(1));
            var modifiedNote = modified[1].NotePhrases[0].PhraseParentNote.ChildNotes[0];
            var originalNote = chart.Harmony.Parts[1].NotePhrases[0].PhraseParentNote.ChildNotes[0];
            Assert.That(modifiedNote.IsNonPitched, Is.True);
            Assert.That(modifiedNote.HarmonyPart, Is.EqualTo(1));
            Assert.That(originalNote.IsNonPitched, Is.False);
            Assert.That(unmodified[1].NotePhrases[0].PhraseParentNote.ChildNotes[0], Is.Not.SameAs(originalNote));
            var practice = modified[1].Clone();
            practice.TrimToTickRange(960, 1440);
            Assert.That(practice.NotePhrases, Is.Empty);
            Assert.That(unmodified[1].NotePhrases, Has.Count.EqualTo(1));
            Assert.That(modified[1].NotePhrases, Has.Count.EqualTo(1));
            Assert.That(chart.Harmony.Parts[1].MergedStaticLyricPhrases, Has.Count.EqualTo(1));
        }
    }

    private static SongChart ChartWithParts()
    {
        var chart = new SongChart(480);
        chart.Vocals.Parts.Add(Part(false, 0));
        for (int index = 0; index < 3; index++)
        {
            chart.Harmony.Parts.Add(Part(true, index));
        }
        return chart;
    }

    private static VocalsPart Part(bool harmony, int index)
    {
        var parent = new VocalNote(NoteFlags.None, false, 0, 0.5, 0, 480);
        parent.AddChildNote(new VocalNote(60 + index, index, VocalNoteType.Lyric, 0, 0.25, 0, 240));
        var phrase = new VocalsPhrase(0, 0.5, 0, 480, parent, new());
        return new VocalsPart(harmony, new() { phrase }, new() { phrase.Clone() }, new(),
            new() { new Phrase(PhraseType.StarPower, 0, 0.5, 0, 480) }, new() { new TextEvent("Part", 0, 0) });
    }
}