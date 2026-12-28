#nullable enable
using System;
using YARG.Core.Engine;
using YARG.Core.Engine.Drums;
using YARG.Core.Engine.Guitar;
using YARG.Core.Engine.Keys;
using YARG.Core.Engine.Vocals;
using YARG.Core.Networking.Protocol;

namespace YARG.Core.Networking.Sync
{
    /// <summary>
    /// Constructs the exact <see cref="BaseStats"/> subclass expected by <c>ScoreScreenMenu</c>
    /// for a remote online seat so mode-specific score cards (Guitar, Drums, Vocals, Pro Keys)
    /// never receive a null cast or bogus accuracy/FC readout.
    /// </summary>
    public static class OnlineRemoteStatsFactory
    {
        private const uint VOCALS_PERCENT_TICK_SCALE = 10000;

        /// <summary>
        /// Returns whether <paramref name="mode"/> has a supported ScoreScreen card prefab.
        /// </summary>
        public static bool IsScoreCardModeSupported(GameMode mode)
        {
            return mode switch
            {
                GameMode.FiveFretGuitar => true,
                GameMode.SixFretGuitar => true,
                GameMode.ProGuitar => true,
                GameMode.FourLaneDrums => true,
                GameMode.FiveLaneDrums => true,
                GameMode.EliteDrums => true,
                GameMode.Vocals => true,
                GameMode.PartyVocals => true,
                GameMode.ProKeys => true,
                _ => false,
            };
        }

        /// <summary>
        /// Builds the mode-matched <see cref="BaseStats"/> instance for a remote seat summary.
        /// Returns <c>null</c> if the seat's <see cref="GameMode"/> has no ScoreCard prefab.
        /// </summary>
        public static BaseStats? CreateStatsForSeat(FinalSeatScoreSummary seat)
        {
            if (seat == null)
            {
                return null;
            }

            BaseStats? stats = seat.GameMode switch
            {
                GameMode.FiveFretGuitar
                or GameMode.SixFretGuitar
                or GameMode.ProGuitar => new GuitarStats(),

                GameMode.FourLaneDrums
                or GameMode.FiveLaneDrums
                or GameMode.EliteDrums => new DrumsStats(),

                GameMode.Vocals
                or GameMode.PartyVocals => CreateVocalsStats(seat),

                GameMode.ProKeys => CreateKeysStats(seat),

                _ => null,
            };

            if (stats == null)
            {
                return null;
            }

            stats.CommittedScore = Math.Max(0, seat.PersonalScore);
            stats.BandBonusScore = Math.Max(0, seat.BandBonusScore);
            stats.NotesHit = Math.Max(0, seat.NotesHit);
            stats.TotalNotes = Math.Max(stats.NotesHit, seat.TotalNotes);
            if (stats is not KeysStats)
            {
                stats.TotalChords = stats.TotalNotes;
            }
            stats.MaxCombo = Math.Max(0, seat.MaxCombo);
            stats.Stars = Math.Clamp(seat.Stars, 0, 6);
            stats.StarPowerRevives = Math.Max(0, seat.StarPowerRevives);
            return stats;
        }

        private static VocalsStats CreateVocalsStats(FinalSeatScoreSummary seat)
        {
            float clamped = Math.Clamp(seat.Percent, 0f, 1f);
            uint ticksHit = (uint) Math.Round(clamped * VOCALS_PERCENT_TICK_SCALE);
            uint ticksMissed = VOCALS_PERCENT_TICK_SCALE - ticksHit;
            return new VocalsStats
            {
                TicksHit = ticksHit,
                TicksMissed = ticksMissed,
            };
        }

        private static KeysStats CreateKeysStats(FinalSeatScoreSummary seat)
        {
            int maxCombo = Math.Max(0, seat.MaxCombo);
            int totalNotes = Math.Max(seat.NotesHit, seat.TotalNotes);
            int totalChords = seat.IsFc
                ? maxCombo
                : Math.Max(totalNotes, maxCombo + 1);
            return new KeysStats
            {
                TotalChords = totalChords,
            };
        }
    }
}
