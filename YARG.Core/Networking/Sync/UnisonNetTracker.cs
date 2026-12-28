using System;
using System.Collections.Generic;

namespace YARG.Core.Networking.Sync
{
    /// <summary>
    /// Host-authoritative multi-peer Unison Star Power coordinator with bounded WAN grace window.
    /// Allows immediate bonus award once every participating seat hits its SP phrase,
    /// while holding failure finalization for up to (MaxPeerTimelineOffsetMs + 250ms) so WAN RTT never causes false misses.
    /// </summary>
    public sealed class UnisonNetTracker
    {
        private sealed class TrackedUnison
        {
            public readonly uint PhraseStartTick;
            public readonly HashSet<byte> ExpectedSeats = new();
            public readonly HashSet<byte> SucceededSeats = new();
            public double FirstReportSongTime = double.PositiveInfinity;
            public bool Awarded;
            public bool Expired;

            public TrackedUnison(uint phraseStartTick)
            {
                PhraseStartTick = phraseStartTick;
            }
        }

        private readonly Dictionary<uint, TrackedUnison> _phrases = new();
        private double _graceSeconds = 0.25;

        public int TotalPhrases => _phrases.Count;
        public int AwardedCount { get; private set; }

        public void Reset(double extraTimelineStaggerSeconds = 0.0)
        {
            _phrases.Clear();
            AwardedCount = 0;
            _graceSeconds = 0.25 + Math.Max(0.0, extraTimelineStaggerSeconds);
        }

        public void RegisterSeatPhrases(byte seatId, IReadOnlyList<uint> phraseStartTicks)
        {
            if (phraseStartTicks == null)
            {
                return;
            }

            for (int i = 0; i < phraseStartTicks.Count; i++)
            {
                uint tick = phraseStartTicks[i];
                if (!_phrases.TryGetValue(tick, out var u))
                {
                    u = new TrackedUnison(tick);
                    _phrases[tick] = u;
                }

                u.ExpectedSeats.Add(seatId);
            }
        }

        public void RemoveSeat(byte seatId)
        {
            foreach (var u in _phrases.Values)
            {
                u.ExpectedSeats.Remove(seatId);
                u.SucceededSeats.Remove(seatId);
            }
        }

        /// <summary>
        /// Records a seat's SP phrase hit. Returns true if this hit completes the Unison for all expected participants!
        /// </summary>
        public bool RecordPhraseHit(uint phraseStartTick, byte seatId, double songInputTime)
        {
            if (!_phrases.TryGetValue(phraseStartTick, out var u))
            {
                return false;
            }

            if (u.Awarded || u.Expired || u.ExpectedSeats.Count < 2)
            {
                return false;
            }

            if (!u.ExpectedSeats.Contains(seatId))
            {
                return false;
            }

            if (double.IsPositiveInfinity(u.FirstReportSongTime))
            {
                u.FirstReportSongTime = songInputTime;
            }

            u.SucceededSeats.Add(seatId);

            if (u.SucceededSeats.Count >= u.ExpectedSeats.Count)
            {
                u.Awarded = true;
                AwardedCount++;
                return true;
            }

            return false;
        }

        public void ExpireStalePhrases(double currentHostSongTime)
        {
            foreach (var u in _phrases.Values)
            {
                if (!u.Awarded && !u.Expired && !double.IsPositiveInfinity(u.FirstReportSongTime))
                {
                    if (currentHostSongTime - u.FirstReportSongTime > _graceSeconds)
                    {
                        u.Expired = true;
                    }
                }
            }
        }
    }
}
