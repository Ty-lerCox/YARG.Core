using System;
using System.Collections.Generic;
using YARG.Core.Networking.Protocol;

namespace YARG.Core.Networking.Sync
{
    /// <summary>
    /// NTP-style clock alignment over unreliable UDP ping/pong samples.
    /// Retains a sliding window and takes the median offset of the lowest-RTT samples
    /// so asymmetric Wi-Fi jitter spikes never skew SongRunner synchronized starts.
    /// </summary>
    public sealed class ClockSyncService
    {
        private readonly struct Sample
        {
            public readonly double RttMs;
            public readonly double OffsetMs; // HostMonoMs - ClientMonoMs

            public Sample(double rttMs, double offsetMs)
            {
                RttMs = rttMs;
                OffsetMs = offsetMs;
            }
        }

        private const int WINDOW_SIZE = 16;
        private const int BEST_SUBSET_SIZE = 8;

        private readonly List<Sample> _samples = new(WINDOW_SIZE);
        private uint _nextSeq = 1;

        public bool HasSync => _samples.Count > 0;
        public double OffsetMs { get; private set; }
        public double BestRttMs { get; private set; }
        public double SmoothedRttMs { get; private set; }

        public void Reset()
        {
            _samples.Clear();
            OffsetMs = 0;
            BestRttMs = 0;
            SmoothedRttMs = 0;
        }

        public ClockPingPacket CreatePing(long clientLocalMonoMs)
        {
            return new ClockPingPacket(_nextSeq++, clientLocalMonoMs);
        }

        public void OnPongReceived(ClockPongPacket pong, long clientRecvMonoMs)
        {
            long t0 = pong.ClientSendMonoMs;
            long t1 = pong.HostRecvMonoMs;
            long t2 = pong.HostSendMonoMs;
            long t3 = clientRecvMonoMs;

            double rtt = Math.Max(0.0, (t3 - t0) - (t2 - t1));
            double offset = ((t1 - t0) + (t2 - t3)) * 0.5;

            if (_samples.Count >= WINDOW_SIZE)
            {
                _samples.RemoveAt(0);
            }

            _samples.Add(new Sample(rtt, offset));
            SmoothedRttMs = _samples.Count == 1 ? rtt : (SmoothedRttMs * 0.8 + rtt * 0.2);
            RecomputeEstimate();
        }

        private void RecomputeEstimate()
        {
            if (_samples.Count == 0)
            {
                return;
            }

            var sortedByRtt = new List<Sample>(_samples);
            sortedByRtt.Sort((a, b) => a.RttMs.CompareTo(b.RttMs));

            BestRttMs = sortedByRtt[0].RttMs;

            int take = Math.Min(BEST_SUBSET_SIZE, sortedByRtt.Count);
            var offsets = new double[take];
            for (int i = 0; i < take; i++)
            {
                offsets[i] = sortedByRtt[i].OffsetMs;
            }

            Array.Sort(offsets);
            int mid = take / 2;
            OffsetMs = (take % 2 == 1)
                ? offsets[mid]
                : (offsets[mid - 1] + offsets[mid]) * 0.5;
        }

        public long HostTimeToLocalMonoMs(long hostMonoMs) =>
            (long) Math.Round(hostMonoMs - OffsetMs);

        public long LocalTimeToHostMonoMs(long localMonoMs) =>
            (long) Math.Round(localMonoMs + OffsetMs);
    }
}
