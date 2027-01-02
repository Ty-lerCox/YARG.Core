using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using MoonscraperChartEditor.Song;
using NUnit.Framework;
using YARG.Core;
using YARG.Core.Chart;
using YARG.Core.Engine;
using YARG.Core.Engine.Guitar;
using YARG.Core.Engine.Guitar.Engines;
using YARG.Core.Engine.Vocals;
using YARG.Core.Engine.Vocals.Engines;
using YARG.Core.Game;
using YARG.Core.Input;
using YARG.Core.IO.Ini;
using YARG.Core.Song;

namespace YARG.Core.UnitTests.Engine
{
    public class VocalsRb3dxFixesTests
    {
        private static SyncTrack Make120BpmSync()
        {
            var sync = new SyncTrack(480);
            sync.Tempos.Add(new TempoChange(120f, 0.0, 0));
            return sync;
        }

        private static readonly VocalsEngineParameters TestVocalParams = new(
            new HitWindowSettings(0.1, 0.1, 1.0, false, 0, 1, 1, 0, 0),
            4,
            VocalsEngineTests.StarMultiplierThresholds,
            VocalsEngineTests.SoloBonusStarMultiplierThresholds,
            1.5f, 0.5f, 0.575, 60.0, true, 1000);

        private static VocalsPart MakeSingleNoteHarmonyPart(int partIndex, float pitch, uint startTick = 480, uint lenTicks = 960)
        {
            double startSec = startTick / 960.0;
            double lenSec = lenTicks / 960.0;
            var phraseParent = new VocalNote(NoteFlags.None, false, startSec, lenSec + 0.2, startTick, lenTicks + 192);
            phraseParent.AddChildNote(new VocalNote(pitch, partIndex, VocalNoteType.Lyric, startSec, lenSec, startTick, lenTicks));
            var lyric = new LyricEvent(LyricSymbolFlags.HarmonyHidden, "Warm", startSec, lenSec, startTick, lenTicks);
            var vPhrase = new VocalsPhrase(startSec, lenSec + 0.2, startTick, lenTicks + 192, phraseParent, new List<LyricEvent> { lyric });
            return new VocalsPart(true, new List<VocalsPhrase> { vPhrase }, new List<VocalsPhrase> { vPhrase }, new(), new(), new());
        }

        [Test]
        public void DollarPrefixedLyrics_AreStrippedAndIncludedInTwoLaneMergedStaticLyrics()
        {
            var song = new MoonSong(480);
            song.AddTempo(120f, 0);
            song.AddTimeSignature(4, 4, 0);

            var h1 = song.GetChart(MoonSong.MoonInstrument.Harmony1, MoonSong.Difficulty.Expert);
            var h2 = song.GetChart(MoonSong.MoonInstrument.Harmony2, MoonSong.Difficulty.Expert);
            var h3 = song.GetChart(MoonSong.MoonInstrument.Harmony3, MoonSong.Difficulty.Expert);

            foreach (var ch in new[] { h1, h2, h3 })
            {
                ch.Add(new MoonPhrase(480, 1440, MoonPhrase.Type.Vocals_ScoringPhrase));
                ch.Add(new MoonPhrase(480, 1440, MoonPhrase.Type.Vocals_StaticLyricPhrase));
                ch.Add(new MoonNote(480, 64, 480));
                ch.Add(new MoonNote(1080, 66, 480));
            }

            h1.Add(new MoonText("lyric Warm", 480));
            h1.Add(new MoonText("lyric glow", 1080));

            h2.Add(new MoonText("lyric $Warm", 480));
            h2.Add(new MoonText("lyric $glow", 1080));

            h3.Add(new MoonText("lyric $Warm", 480));
            h3.Add(new MoonText("lyric $glow", 1080));

            var loader = new MoonSongLoader(song, ParseSettings.Default);
            var harmTrack = loader.LoadVocalsTrack(Instrument.Harmony);
            var harm2 = harmTrack.Parts[1];

            var h2NoteWords = harm2.NotePhrases.SelectMany(p => p.Lyrics).Select(l => l.Text).ToArray();
            Assert.That(h2NoteWords, Is.EqualTo(new[] { "Warm", "glow" }));

            var mergedStaticWords = harm2.MergedStaticLyricPhrases.SelectMany(p => p.Lyrics).Select(l => l.Text).ToArray();
            Assert.That(mergedStaticWords, Is.EqualTo(new[] { "Warm", "glow" }));
        }

        [Test]
        public void SongIni_SongScrollSpeed_ComputesRb3MillisecondScalingFactor()
        {
            static float? ParseScrollIni(string iniLine)
            {
                string path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.ini");
                try
                {
                    File.WriteAllText(path, "[song]\nname = Test\nartist = Test\n" + iniLine + "\n", Encoding.UTF8);
                    var modifiers = SongIniHandler.ReadSongIniFile(path);
                    var meta = SongMetadata.Default;
                    SongMetadata.FillFromIni(ref meta, modifiers);
                    return meta.VocalScrollSpeedScalingFactor;
                }
                finally
                {
                    if (File.Exists(path)) File.Delete(path);
                }
            }

            Assert.That(ParseScrollIni("song_scroll_speed = 2300"), Is.Null);
            Assert.That(ParseScrollIni("song_scroll_speed = 3000"), Is.EqualTo(2300f / 3000f).Within(0.0001f));
            Assert.That(ParseScrollIni("song_scroll_speed = 1850"), Is.EqualTo(2300f / 1850f).Within(0.0001f));
            Assert.That(ParseScrollIni("song_scroll_speed = 1700"), Is.EqualTo(2300f / 1700f).Within(0.0001f));
        }

        [Test]
        public void AnyMicHarmony_AllowedPartsMaskAndCombinedUnisonAllocator_ScoreCorrectly()
        {
            var sync = Make120BpmSync();

            // Unison phrase where H1 and H2 both sing MIDI 64, and H3 sings MIDI 67
            var parts = new[]
            {
                MakeSingleNoteHarmonyPart(0, 64f),
                MakeSingleNoteHarmonyPart(1, 64f),
                MakeSingleNoteHarmonyPart(2, 67f),
            };
            var primary = parts[0].CloneAsInstrumentDifficulty();
            var merged1 = PartyVocalsCoordinatorEngine.BuildMergedTrack(parts, primary);
            var merged2 = PartyVocalsCoordinatorEngine.BuildMergedTrack(parts, primary);

            var singer1 = new PartyVocalsCoordinatorEngine(merged1, parts, sync, TestVocalParams.CloneForEngine(), isBot: false, micCount: 1);
            var singer2 = new PartyVocalsCoordinatorEngine(merged2, parts, sync, TestVocalParams.CloneForEngine(), isBot: false, micCount: 1);

            for (double t = 0.45; t <= 1.55; t += 1.0 / 60.0)
            {
                var inp1 = new GameInput(t, PartyVocalsInput.Pack(0, VocalsAction.Pitch), 64f);
                var inp2 = new GameInput(t, PartyVocalsInput.Pack(0, VocalsAction.Pitch), 64f);
                singer1.QueueInput(ref inp1);
                singer2.QueueInput(ref inp2);
                singer1.Update(t);
                singer2.Update(t);
            }

            Span<double> combined = stackalloc double[3];
            bool ok = PartyVocalsCoordinatorEngine.TryCombineMetersAcrossCoordinators(new[] { singer1, singer2 }, combined);
            Assert.That(ok, Is.True);
            Assert.That(combined[0], Is.GreaterThan(0.75));
            Assert.That(combined[1], Is.GreaterThan(0.75));
            Assert.That(combined[2], Is.EqualTo(0.0).Within(0.001));

            // When AllowedPartsMask locks a singer strictly to H1 (bit 0), singing H3 (MIDI 67) scores 0 on H3
            var lockedMerged = PartyVocalsCoordinatorEngine.BuildMergedTrack(parts, primary);
            var lockedSinger = new PartyVocalsCoordinatorEngine(lockedMerged, parts, sync, TestVocalParams.CloneForEngine(), isBot: false, micCount: 1)
            {
                AllowedPartsMask = 1u << 0,
            };
            for (double t = 0.48; t <= 1.48; t += 0.02)
            {
                var inp = new GameInput(t, PartyVocalsInput.Pack(0, VocalsAction.Pitch), 67f);
                lockedSinger.QueueInput(ref inp);
                lockedSinger.Update(t);
            }
            Assert.That(lockedSinger.CanonicalMeters[2], Is.EqualTo(0.0).Within(0.001));
        }

        [Test]
        public void PostFailFreePlay_FreezesEngineScoringAndPinsHappinessAtZero()
        {
            var sync = Make120BpmSync();
            var notes = new List<GuitarNote>
            {
                new(FiveFretGuitarFret.Green, GuitarNoteType.Strum, GuitarNoteFlags.None, NoteFlags.None, 1.0, 0.0, 960, 0),
                new(FiveFretGuitarFret.Red, GuitarNoteType.Strum, GuitarNoteFlags.None, NoteFlags.None, 2.0, 0.0, 1920, 0),
            };
            var diff = new InstrumentDifficulty<GuitarNote>(Instrument.FiveFretGuitar, Difficulty.Expert, notes, new(), new());
            var gParams = EnginePreset.Default.FiveFretGuitar.Create(
                VocalsEngineTests.StarMultiplierThresholds,
                VocalsEngineTests.SoloBonusStarMultiplierThresholds,
                false);
            var engine = new YargFiveFretGuitarEngine(diff, sync, gParams, isBot: false);

            var em = new EngineManager();
            var container = em.Register(engine, diff, new SongChart(480), RockMeterPreset.Normal);
            em.InitializeHappiness(noFail: false);

            var fretDown1 = GameInput.Create(1.0, GuitarAction.GreenFret, true);
            var strum1 = GameInput.Create(1.0, GuitarAction.StrumDown, true);
            var strum1Up = GameInput.Create(1.05, GuitarAction.StrumDown, false);
            var fretUp1 = GameInput.Create(1.05, GuitarAction.GreenFret, false);
            engine.QueueInput(ref fretDown1);
            engine.QueueInput(ref strum1);
            engine.QueueInput(ref strum1Up);
            engine.QueueInput(ref fretUp1);
            engine.Update(1.1);

            int scoreBeforeFreeze = engine.EngineStats.TotalScore;
            Assert.That(scoreBeforeFreeze, Is.GreaterThan(0));

            bool secondFailTriggered = false;
            em.OnSongFailed += () => secondFailTriggered = true;
            em.EnterPostFailFreePlay();

            Assert.That(engine.IsScoringFrozen, Is.True);
            Assert.That(em.Happiness, Is.EqualTo(0f));
            Assert.That(container.Happiness, Is.EqualTo(0f));

            var fretDown2 = GameInput.Create(2.0, GuitarAction.RedFret, true);
            var strum2 = GameInput.Create(2.0, GuitarAction.StrumDown, true);
            engine.QueueInput(ref fretDown2);
            engine.QueueInput(ref strum2);
            engine.Update(2.1);

            Assert.That(engine.EngineStats.TotalScore, Is.EqualTo(scoreBeforeFreeze));
            Assert.That(em.Happiness, Is.EqualTo(0f));
            Assert.That(secondFailTriggered, Is.False);
        }
    }
}
