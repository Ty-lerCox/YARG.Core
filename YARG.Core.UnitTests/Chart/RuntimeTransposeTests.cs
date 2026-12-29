using System.Collections.Generic;
using System.IO;
using NUnit.Framework;
using YARG.Core.Audio;
using YARG.Core.Chart;
using YARG.Core.Chart.RealGuitar;

namespace YARG.Core.UnitTests.Chart
{
    public class RuntimeTransposeTests
    {
        [Test]
        public void DefaultPureDigitalTranspose_KeepOriginalCapo_Capo4()
        {
            // Default behavior (smartCapoSubtraction: false): keep physical capo on Fret 4, shift monitor full -6 st
            var defaultPlan = RealGuitarTranspose.Compute(originalCapo: 4, uniformTuningOffset: 0, songTranspose: -6);
            Assert.That(defaultPlan.SmartCapoSubtraction, Is.False);
            Assert.That(defaultPlan.CapoDrop, Is.EqualTo(0));
            Assert.That(defaultPlan.EffectiveCapo, Is.EqualTo(4));
            Assert.That(defaultPlan.GuitarMonitorShift, Is.EqualTo(-6));
        }

        [Test]
        public void SmartCapoSubtraction_Wonderwall_Capo2()
        {
            // Opt-in Smart Capo Subtraction (smartCapoSubtraction: true):
            // Wonderwall: Capo 2, Standard E, Key Shift -4 -> Capo OFF (0), Guitar Monitor -2
            var planMinus4 = RealGuitarTranspose.Compute(originalCapo: 2, uniformTuningOffset: 0, songTranspose: -4, smartCapoSubtraction: true);
            Assert.That(planMinus4.CapoDrop, Is.EqualTo(2));
            Assert.That(planMinus4.EffectiveCapo, Is.EqualTo(0));
            Assert.That(planMinus4.GuitarMonitorShift, Is.EqualTo(-2));
            Assert.That(planMinus4.DetectorTuningDelta, Is.EqualTo(0));

            // Key Shift -2 -> Capo OFF (0), Guitar Monitor 0 (zero DSP shift!)
            var planMinus2 = RealGuitarTranspose.Compute(originalCapo: 2, uniformTuningOffset: 0, songTranspose: -2, smartCapoSubtraction: true);
            Assert.That(planMinus2.CapoDrop, Is.EqualTo(2));
            Assert.That(planMinus2.EffectiveCapo, Is.EqualTo(0));
            Assert.That(planMinus2.GuitarMonitorShift, Is.EqualTo(0));

            // Key Shift -1 -> Capo 1, Guitar Monitor 0
            var planMinus1 = RealGuitarTranspose.Compute(originalCapo: 2, uniformTuningOffset: 0, songTranspose: -1, smartCapoSubtraction: true);
            Assert.That(planMinus1.CapoDrop, Is.EqualTo(1));
            Assert.That(planMinus1.EffectiveCapo, Is.EqualTo(1));
            Assert.That(planMinus1.GuitarMonitorShift, Is.EqualTo(0));

            // Key Shift 0 -> Capo 2, Guitar Monitor 0
            var plan0 = RealGuitarTranspose.Compute(originalCapo: 2, uniformTuningOffset: 0, songTranspose: 0, smartCapoSubtraction: true);
            Assert.That(plan0.CapoDrop, Is.EqualTo(0));
            Assert.That(plan0.EffectiveCapo, Is.EqualTo(2));
            Assert.That(plan0.GuitarMonitorShift, Is.EqualTo(0));

            // Key Shift +2 -> Capo stays 2, Guitar Monitor +2
            var planPlus2 = RealGuitarTranspose.Compute(originalCapo: 2, uniformTuningOffset: 0, songTranspose: 2, smartCapoSubtraction: true);
            Assert.That(planPlus2.CapoDrop, Is.EqualTo(0));
            Assert.That(planPlus2.EffectiveCapo, Is.EqualTo(2));
            Assert.That(planPlus2.GuitarMonitorShift, Is.EqualTo(2));
        }

        [Test]
        public void VirtualStandardTuning_Yesterday_DStandard_And_DropD()
        {
            int dStdOffset = RealGuitarTranspose.GetUniformTuningOffset(new[] { -2, -2, -2, -2, -2, -2 }, 6);
            Assert.That(dStdOffset, Is.EqualTo(-2));

            int dropDOffset = RealGuitarTranspose.GetUniformTuningOffset(new[] { -2, 0, 0, 0, 0, 0 }, 6);
            Assert.That(dropDOffset, Is.EqualTo(0));

            // Yesterday at Key Shift -3 with KeepStandardTuning ON -> Standard E (+2 detector delta), Monitor -5
            var planKeepStd = RealGuitarTranspose.Compute(0, dStdOffset, songTranspose: -3, keepStandardTuning: true);
            Assert.That(planKeepStd.VirtualStandardTuning, Is.True);
            Assert.That(planKeepStd.DetectorTuningDelta, Is.EqualTo(2));
            Assert.That(planKeepStd.GuitarMonitorShift, Is.EqualTo(-5));

            // Yesterday at Key Shift 0 with KeepStandardTuning ON -> Standard E, Monitor -2
            var planOrigKeepStd = RealGuitarTranspose.Compute(0, dStdOffset, songTranspose: 0, keepStandardTuning: true);
            Assert.That(planOrigKeepStd.VirtualStandardTuning, Is.True);
            Assert.That(planOrigKeepStd.GuitarMonitorShift, Is.EqualTo(-2));

            // Yesterday at Key Shift -3 with KeepStandardTuning OFF -> D Standard (0 delta), Monitor -3
            var planNoVirtual = RealGuitarTranspose.Compute(0, dStdOffset, songTranspose: -3, keepStandardTuning: false);
            Assert.That(planNoVirtual.VirtualStandardTuning, Is.False);
            Assert.That(planNoVirtual.DetectorTuningDelta, Is.EqualTo(0));
            Assert.That(planNoVirtual.GuitarMonitorShift, Is.EqualTo(-3));
        }

        [Test]
        public void ProGuitarNote_ApplyCapoDrop_ShiftsFretsPreservingOpen()
        {
            // Em7 at Capo 2: Low E open (0), A fret 4, D fret 4, B fret 5
            var lowE = new ProGuitarNote(0, 0, ProGuitarNoteType.Strum, ProGuitarNoteFlags.None, NoteFlags.None, 1.0, 0.5, 480, 240)
            {
                AnchorFret = 3,
            };
            var aStr = new ProGuitarNote(1, 4, ProGuitarNoteType.Strum, ProGuitarNoteFlags.None, NoteFlags.None, 1.0, 0.5, 480, 240)
            {
                SlideToFret = 6,
                AnchorFret = 3,
            };
            lowE.AddChildNote(aStr);

            lowE.ApplyCapoDrop(2);

            Assert.That(lowE.Fret, Is.EqualTo(0));
            Assert.That(lowE.AnchorFret, Is.EqualTo(1));
            Assert.That(aStr.Fret, Is.EqualTo(2));
            Assert.That(aStr.SlideToFret, Is.EqualTo(4));
            Assert.That(aStr.AnchorFret, Is.EqualTo(1));
        }

        [Test]
        public void ApplyVocalTranspose_ShiftsNotesSlidesRanges_AndProtectsTalkiesAndSharedPhrases()
        {
            var chart = new SongChart(480);

            var phraseParent = new VocalNote(NoteFlags.None, isPercussionPhrase: false, 0, 4.0, 0, 1920);
            var sung = new VocalNote(60f, 0, VocalNoteType.Lyric, 0.5, 0.5, 240, 240);
            var slide = new VocalNote(62f, 0, VocalNoteType.Lyric, 1.0, 0.5, 480, 240);
            sung.AddChildNote(slide);
            var lowClamp = new VocalNote(38f, 0, VocalNoteType.Lyric, 1.5, 0.5, 720, 240);
            var talkie = new VocalNote(-1f, 0, VocalNoteType.Lyric, 2.0, 0.5, 960, 240);
            var perc = new VocalNote(-1f, 0, VocalNoteType.Percussion, 2.5, 0.2, 1200, 96);

            phraseParent.AddChildNote(sung);
            phraseParent.AddChildNote(lowClamp);
            phraseParent.AddChildNote(talkie);
            phraseParent.AddChildNote(perc);

            var phrase1 = new VocalsPhrase(0, 4.0, 0, 1920, phraseParent, new List<LyricEvent>());
            // Simulate StaticLyricPhrases sharing the same PhraseParentNote reference!
            var staticShared = new VocalsPhrase(0, 2.0, 0, 960, phraseParent, new List<LyricEvent>());

            var part = new VocalsPart(
                isHarmony: false,
                notePhrases: new List<VocalsPhrase> { phrase1 },
                staticLyricPhrases: new List<VocalsPhrase> { staticShared },
                mergedPhrases: new List<VocalsPhrase>(),
                otherPhrases: new List<Phrase>(),
                text: new List<TextEvent>());

            chart.Vocals.Parts.Add(part);
            chart.Vocals.RangeShifts.Add(new VocalsRangeShift(54f, 66f, 0, 0, 0, 0));

            chart.ApplyVocalTranspose(-4);

            // Must shift ONCE (not twice despite shared staticShared!)
            Assert.That(sung.Pitch, Is.EqualTo(56f));
            Assert.That(slide.Pitch, Is.EqualTo(58f));
            // Clamped at 36 (38 - 4 = 34 -> 36)
            Assert.That(lowClamp.Pitch, Is.EqualTo(36f));
            // Talkie and percussion untouched
            Assert.That(talkie.Pitch, Is.EqualTo(-1f));
            Assert.That(perc.Pitch, Is.EqualTo(-1f));
            // Range shift also transposed
            Assert.That(chart.Vocals.RangeShifts[0].MinimumPitch, Is.EqualTo(50f));
            Assert.That(chart.Vocals.RangeShifts[0].MaximumPitch, Is.EqualTo(62f));
        }

        [Test]
        public void IsPitchedStem_ExcludesDrumsCrowdAndSfx()
        {
            Assert.That(AudioHelpers.IsPitchedStem(SongStem.Song), Is.True);
            Assert.That(AudioHelpers.IsPitchedStem(SongStem.Guitar), Is.True);
            Assert.That(AudioHelpers.IsPitchedStem(SongStem.Bass), Is.True);
            Assert.That(AudioHelpers.IsPitchedStem(SongStem.Rhythm), Is.True);
            Assert.That(AudioHelpers.IsPitchedStem(SongStem.Keys), Is.True);
            Assert.That(AudioHelpers.IsPitchedStem(SongStem.Vocals), Is.True);

            Assert.That(AudioHelpers.IsPitchedStem(SongStem.Drums1), Is.False);
            Assert.That(AudioHelpers.IsPitchedStem(SongStem.Drums2), Is.False);
            Assert.That(AudioHelpers.IsPitchedStem(SongStem.Drums3), Is.False);
            Assert.That(AudioHelpers.IsPitchedStem(SongStem.Drums4), Is.False);
            Assert.That(AudioHelpers.IsPitchedStem(SongStem.Crowd), Is.False);
            Assert.That(AudioHelpers.IsPitchedStem(SongStem.DrumSfx), Is.False);
            Assert.That(AudioHelpers.IsPitchedStem(SongStem.Sfx), Is.False);
            Assert.That(AudioHelpers.IsPitchedStem(SongStem.Metronome), Is.False);
        }

        [Test]
        public void RealGuitarLink_DefaultTranspose_RoundTripsAndClamps()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "yarg-rg-link-test-" + Path.GetRandomFileName());
            Directory.CreateDirectory(tempDir);
            try
            {
                var link = new RealGuitarLink
                {
                    SongFolder = tempDir,
                    Source = "realguitar-tab.json",
                    Guitar = "Lead",
                    Offset = 0,
                    DefaultTranspose = -4,
                };
                link.Save();

                var loaded = RealGuitarLink.TryLoad(tempDir);
                Assert.That(loaded, Is.Not.Null);
                Assert.That(loaded!.DefaultTranspose, Is.EqualTo(-4));

                // Out-of-range value in JSON clamps safely to [-6, +6]
                File.WriteAllText(RealGuitarLink.GetPath(tempDir),
                    "{\"source\":\"realguitar-tab.json\",\"guitar\":\"Lead\",\"defaultTranspose\":-9}");
                var clamped = RealGuitarLink.TryLoad(tempDir);
                Assert.That(clamped, Is.Not.Null);
                Assert.That(clamped!.DefaultTranspose, Is.EqualTo(-6));
            }
            finally
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, recursive: true);
                }
            }
        }
    }
}
