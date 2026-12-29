using System;
using System.Collections.Generic;
using NUnit.Framework;
using YARG.Core.Chart.RealGuitar;
using YARG.Core.Engine.ProGuitar.Detection;

namespace YARG.Core.UnitTests.Chart
{
    public class CapoIntonationUxTests
    {
        [Test]
        public void PlainEnglishCopy_FirstDayOfMyLife_Capo4_KeepCapoVsMoveCapo()
        {
            // 1. Original Key (0 st), Default Keep Capo on Fret 4
            var origPlan = RealGuitarTranspose.Compute(originalCapo: 4, uniformTuningOffset: 0, songTranspose: 0);
            Assert.That(origPlan.FormatModeLabel(), Is.EqualTo("Keep Capo on Fret 4 (Drop Pedal)"));
            Assert.That(origPlan.FormatPhysicalCapoAction(), Is.EqualTo("Clamp Capo on Fret 4"));
            Assert.That(origPlan.FormatDropPedalSummary(), Is.EqualTo("Natural Tone (0 st)"));
            Assert.That(origPlan.FormatPlainEnglishBanner(), Is.EqualTo("Clamp Capo on Fret 4 \u00B7 Natural Tone (0 st)"));
            Assert.That(origPlan.FormatPlainEnglishBanner(), Does.Not.Contain("\u2014"));

            // 2. Shifted -6 st, Default Keep Capo on Fret 4 (Drop Pedal -6 st)
            var keepMinus6 = RealGuitarTranspose.Compute(originalCapo: 4, uniformTuningOffset: 0, songTranspose: -6);
            Assert.That(keepMinus6.FormatModeLabel(), Is.EqualTo("Keep Capo on Fret 4 (Drop Pedal)"));
            Assert.That(keepMinus6.FormatPhysicalCapoAction(), Is.EqualTo("Keep Capo on Fret 4"));
            Assert.That(keepMinus6.FormatDropPedalSummary(), Is.EqualTo("Drop Pedal -6 st"));
            Assert.That(keepMinus6.FormatPlainEnglishBanner(), Is.EqualTo("Keep Capo on Fret 4 (Drop Pedal -6 st)"));
            // Backward-compatible FormatCapoStatusBanner preserved for existing QoL suite
            Assert.That(keepMinus6.FormatCapoStatusBanner(), Is.EqualTo("CAPO FRET 4 \u00B7 DIGITAL SHIFT -6 ST"));

            // 3. Shifted -6 st, Opt-In Move Physical Capo (Take Capo OFF + Drop Pedal -2 st)
            var moveMinus6 = RealGuitarTranspose.Compute(originalCapo: 4, uniformTuningOffset: 0, songTranspose: -6, smartCapoSubtraction: true);
            Assert.That(moveMinus6.FormatModeLabel(), Is.EqualTo("Move Physical Capo"));
            Assert.That(moveMinus6.FormatPhysicalCapoAction(), Is.EqualTo("Take Capo OFF (Was Fret 4)"));
            Assert.That(moveMinus6.FormatDropPedalSummary(), Is.EqualTo("Drop Pedal -2 st"));
            Assert.That(moveMinus6.FormatPlainEnglishBanner(), Is.EqualTo("Move Physical Capo: Take Capo OFF (Was Fret 4) \u00B7 Drop Pedal -2 st"));

            // 4. Shifted -2 st, Opt-In Move Physical Capo (Slide to Fret 2 + Natural Tone 0 st)
            var moveMinus2 = RealGuitarTranspose.Compute(originalCapo: 4, uniformTuningOffset: 0, songTranspose: -2, smartCapoSubtraction: true);
            Assert.That(moveMinus2.FormatPhysicalCapoAction(), Is.EqualTo("Slide Capo to Fret 2 (Was Fret 4)"));
            Assert.That(moveMinus2.FormatDropPedalSummary(), Is.EqualTo("Natural Tone (0 st)"));

            // 5. Virtual Standard E badge on Eb / D-Standard songs
            var virtualEb = RealGuitarTranspose.Compute(originalCapo: 0, uniformTuningOffset: -1, songTranspose: 0, keepStandardTuning: true);
            Assert.That(virtualEb.FormatVirtualTuningBadge(), Is.EqualTo("Stay in Standard E (Drop Pedal -1 st)"));
        }

        [Test]
        public void CapoTrimCents_ClampsAt30_AndShiftsExpectedMidiOnlyWhenCapoActive()
        {
            Assert.That(RealGuitarTranspose.ClampCapoTrimCents(24.0), Is.EqualTo(24.0));
            Assert.That(RealGuitarTranspose.ClampCapoTrimCents(45.0), Is.EqualTo(30.0));
            Assert.That(RealGuitarTranspose.ClampCapoTrimCents(-48.0), Is.EqualTo(-30.0));
            Assert.That(RealGuitarTranspose.ClampCapoTrimCents(double.NaN), Is.EqualTo(0.0));

            // G3 open string = MIDI 55, Capo 4, open-at-capo (fret 0) -> MIDI 59 + 0.24 (+24c trim)
            double capoTrimmed = RealGuitarTranspose.ComputeExpectedNoteMidi(
                openStringMidi: 55,
                detectorTuningDelta: 0,
                effectiveCapo: 4,
                highwayFret: 0,
                arrangementCentOffset: 0.0,
                capoTrimCents: 24.0);
            Assert.That(capoTrimmed, Is.EqualTo(59.24).Within(1e-6));

            // Open-neck song (effectiveCapo == 0) ignores residual capoTrimCents
            double openNeck = RealGuitarTranspose.ComputeExpectedNoteMidi(
                openStringMidi: 55,
                detectorTuningDelta: 0,
                effectiveCapo: 0,
                highwayFret: 2,
                arrangementCentOffset: 0.0,
                capoTrimCents: 24.0);
            Assert.That(openNeck, Is.EqualTo(57.0).Within(1e-6));
        }

        [Test]
        public void HighwayFretFormatting_PhysicalPrimary_WithRelativeHints_AndToggle()
        {
            // Default (capoRelativePrimary: false): physical 5, 6, 7 primary + (+1), (+2), (+3) hints
            Assert.That(RealGuitarTranspose.FormatPrimaryFretLabel(5, effectiveCapo: 4, capoRelativePrimary: false), Is.EqualTo("5"));
            Assert.That(RealGuitarTranspose.FormatSecondaryFretHint(5, effectiveCapo: 4, capoRelativePrimary: false), Is.EqualTo("(+1)"));
            Assert.That(RealGuitarTranspose.FormatSecondaryFretHint(4, effectiveCapo: 4, capoRelativePrimary: false), Is.Empty);

            // Opt-in Settings toggle (capoRelativePrimary: true): relative 1, 2, 3 primary + (5), (6), (7) hints
            Assert.That(RealGuitarTranspose.FormatPrimaryFretLabel(5, effectiveCapo: 4, capoRelativePrimary: true), Is.EqualTo("1"));
            Assert.That(RealGuitarTranspose.FormatSecondaryFretHint(5, effectiveCapo: 4, capoRelativePrimary: true), Is.EqualTo("(5)"));
        }

        [Test]
        public void DetectSuspectedCapoFret_CatchesCapoLeftOnDuringStep1OpenTune()
        {
            // Player leaves Capo 4 on and plucks low E (open target 40.0, hears G#2 +18c = 44.18)
            Assert.That(RealGuitarNoteDetector.DetectSuspectedCapoFret(40.0, 44.18), Is.EqualTo(4));
            // Capo 2 left on (+12c)
            Assert.That(RealGuitarNoteDetector.DetectSuspectedCapoFret(45.0, 47.12), Is.EqualTo(2));
            // Normal open string slightly sharp (+25c) -> NOT a capo!
            Assert.That(RealGuitarNoteDetector.DetectSuspectedCapoFret(40.0, 40.25), Is.EqualTo(0));
        }

        [Test]
        public void SimultaneousSixStringCapoStrum_MeasuresAllStringsAndFlagsSharpGString()
        {
            const int sampleRate = 48000;
            var detector = new RealGuitarNoteDetector(sampleRate);

            // Capo 4 targets on Standard E: G#2 (44), C#3 (49), F#3 (54), B3 (59), D#4 (63), G#4 (68)
            double[] capo4Targets = { 44, 49, 54, 59, 63, 68 };
            double[] injectedOffsetsCents = { 5.0, 7.0, 12.0, 24.0, 8.0, 4.0 }; // G string pulled +24c sharp!

            detector.SetCapoStrumTargets(capo4Targets);

            // Synthesize 0.35s simultaneous 6-string guitar strum with 4 natural harmonics per string
            int totalSamples = (int) (sampleRate * 0.35);
            float[] samples = new float[totalSamples];
            double[] harmonicAmps = { 1.0, 0.72, 0.45, 0.28 };
            for (int n = 0; n < totalSamples; n++)
            {
                double t = n / (double) sampleRate;
                double env = Math.Exp(-t * 1.8);
                double sVal = 0.0;
                for (int s = 0; s < 6; s++)
                {
                    double actualMidi = capo4Targets[s] + injectedOffsetsCents[s] / 100.0;
                    double f0 = 440.0 * Math.Pow(2.0, (actualMidi - 69.0) / 12.0);
                    for (int h = 1; h <= 4; h++)
                    {
                        sVal += 0.04 * env * harmonicAmps[h - 1] * Math.Sin(2.0 * Math.PI * f0 * h * t + s * 0.37);
                    }
                }
                samples[n] = (float) sVal;
            }

            var outputs = new List<DetectorOutput>();
            detector.Process(samples, 0.35, outputs);

            double[] measured = new double[6];
            int count = detector.CopyCapoStrumCents(measured);
            Assert.That(count, Is.EqualTo(6));

            var eval = RealGuitarNoteDetector.EvaluateCapoIntonation(measured);
            Assert.That(eval.AllStringsHeard, Is.True, $"Measured {eval.MeasuredCount}/6 strings");
            Assert.That(eval.NeedsAttention, Is.True);
            Assert.That(eval.WorstStringIndex, Is.EqualTo(3)); // G string!
            Assert.That(eval.WorstCents, Is.EqualTo(24.0).Within(3.0));
            Assert.That(eval.RecommendedTrimCents, Is.InRange(7.0, 12.0));
        }

        [Test]
        public void SharpCapoChord_FailsUntrimmed_ThenPassesAfterOneClickCapoTrim()
        {
            const int sampleRate = 48000;

            // Capo 4 C-shape chord (E Major sounding): G#2(44), E3(52), G#3(56), B3(59), E4(64), G#4(68)
            // Simulate heavy spring capo pulling strings +38 cents sharp (past FitsChord's +/-35c limit!)
            int[] strings = { 0, 1, 2, 3, 4, 5 };
            int[] openMidis = { 40, 45, 50, 55, 59, 64 };
            int[] highwayFrets = { 0, 7, 6, 0, 5, 0 };
            const double sharpPullCents = 38.0;

            int totalSamples = (int) (sampleRate * 0.35);
            float[] samples = new float[totalSamples];
            // Lead with 60ms silence then sharp pick attack at t = 0.06s so DetectOnset fires cleanly
            for (int n = (int) (sampleRate * 0.06); n < totalSamples; n++)
            {
                double t = (n - sampleRate * 0.06) / sampleRate;
                double env = Math.Exp(-t * 2.5);
                double sum = 0.0;
                for (int i = 0; i < 6; i++)
                {
                    int physFret = highwayFrets[i] == 0 ? 4 : highwayFrets[i];
                    double soundingMidi = openMidis[i] + physFret + sharpPullCents / 100.0;
                    double f0 = 440.0 * Math.Pow(2.0, (soundingMidi - 69.0) / 12.0);
                    double noteSample = 0.0;
                    for (int h = 1; h <= 8; h++)
                    {
                        noteSample += (1.0 / h) * Math.Sin(2.0 * Math.PI * f0 * h * t + i * 0.29);
                    }
                    sum += 0.035 * env * noteSample;
                }
                samples[n] = (float) sum;
            }

            // 1. Untrimmed detector (0c trim): misses due to +38c > +/-35c FitsChord wall, AND records sharp drift!
            var untrimmedDetector = new RealGuitarNoteDetector(sampleRate);
            var untrimmedNotes = new ExpectedNote[6];
            for (int i = 0; i < 6; i++)
            {
                double midi = RealGuitarTranspose.ComputeExpectedNoteMidi(openMidis[i], 0, 4, highwayFrets[i], 0.0, capoTrimCents: 0.0);
                untrimmedNotes[i] = new ExpectedNote(strings[i], highwayFrets[i], midi);
            }
            untrimmedDetector.SetExpected(new[]
            {
                new ExpectedChord { Id = 1, Time = 0.08, EndTime = 0.30, Notes = untrimmedNotes }
            });

            var untrimmedOut = new List<DetectorOutput>();
            untrimmedDetector.Process(samples, 0.35, untrimmedOut);
            Assert.That(untrimmedOut, Is.Empty, "Untrimmed +38c chord should fail FitsChord's +/-35c purity wall");
            Assert.That(untrimmedDetector.RollingCentsBias, Is.GreaterThan(25.0), "Rolling intonation health must capture sharp drift even on missed chords");
            Assert.That(untrimmedDetector.RecentIntonationMissCount, Is.GreaterThan(0));

            // 2. After 1-click Auto-Trim Capo Pitch (+24c trim, within +/-30c cap -> residual +14c < 35c): HITS!
            var trimmedDetector = new RealGuitarNoteDetector(sampleRate);
            var trimmedNotes = new ExpectedNote[6];
            for (int i = 0; i < 6; i++)
            {
                double midi = RealGuitarTranspose.ComputeExpectedNoteMidi(openMidis[i], 0, 4, highwayFrets[i], 0.0, capoTrimCents: 24.0);
                trimmedNotes[i] = new ExpectedNote(strings[i], highwayFrets[i], midi);
            }
            trimmedDetector.SetExpected(new[]
            {
                new ExpectedChord { Id = 1, Time = 0.08, EndTime = 0.30, Notes = trimmedNotes }
            });

            var trimmedOut = new List<DetectorOutput>();
            trimmedDetector.Process(samples, 0.35, trimmedOut);
            Assert.That(trimmedOut, Is.Not.Empty, "1-click Auto-Trim Capo Pitch (+24c) brings +38c pull inside +/-35c chord window");
        }

        [Test]
        public void LiveChartedSongs_RealGuitarLinker_And_BothCapoModes_ValidateCleanly()
        {
            const string root = @"G:\My Drive\Rockband\Charted Songs AI";
            if (!System.IO.Directory.Exists(root))
            {
                Assert.Pass("Live AI-charted songs folder not mounted on this machine; skipping live song scan.");
                return;
            }

            string[] songs = { "Cover - Wonderwall", "Brett Dennen - Ain't No Reason", "The Beatles - Yesterday" };
            foreach (string song in songs)
            {
                string dir = System.IO.Path.Combine(root, song);
                if (!System.IO.Directory.Exists(dir)) continue;

                var link = RealGuitarLink.TryLoad(dir);
                Assert.That(link, Is.Not.Null, song);
                var arrs = RealGuitarArrangementFile.Load(link!.SourcePath);
                Assert.That(arrs, Is.Not.Empty, song);

                int defShift = link.DefaultTranspose ?? 0;
                foreach (var a in arrs)
                {
                    var keepPlan = RealGuitarTranspose.ComputeForArrangement(a, defShift, keepStandardTuning: true, smartCapoSubtraction: false);
                    var movePlan = RealGuitarTranspose.ComputeForArrangement(a, defShift, keepStandardTuning: true, smartCapoSubtraction: true);
                    Assert.That(keepPlan.EffectiveCapo, Is.EqualTo(a.Capo));
                    Assert.That(movePlan.EffectiveCapo, Is.LessThanOrEqualTo(a.Capo));
                    Assert.That(keepPlan.FormatPlainEnglishBanner(), Does.Not.Contain("\u2014"));
                    Assert.That(movePlan.FormatPlainEnglishBanner(), Does.Not.Contain("\u2014"));
                }
            }
        }
    }
}
