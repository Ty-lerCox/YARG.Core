using System;
using System.Collections.Generic;
using YARG.Core.Input;
using YARG.Core.Networking.Protocol;

namespace YARG.Core.Networking.Sync
{
    /// <summary>
    /// Outbound rolling-redundancy GameInput buffer for a single local seat (Phase B).
    /// Retains the most recent ~160 ms of inputs so each UnreliableFast packet repeats recent
    /// inputs and recovers cleanly from 10-15% packet loss or UDP reordering with zero stuck sustains.
    /// </summary>
    public sealed class OutboundSeatInputWindow
    {
        private readonly List<SequencedNetInput> _recentInputs = new(64);
        private uint _nextInputSeq = 1;
        private ushort _nextBatchSeq;
        private ushort _generation = 1;

        public byte SeatId { get; }
        public ushort Generation => _generation;
        public long TotalInputsRecorded { get; private set; }
        public long TotalBatchesBuilt { get; private set; }

        public OutboundSeatInputWindow(byte seatId)
        {
            SeatId = seatId;
        }

        public uint RecordInput(GameInput input) =>
            RecordInput(input.Time, input.Action, input.Integer);

        public uint RecordInput(double songInputTime, int action, int rawValue)
        {
            uint seq = _nextInputSeq++;
            _recentInputs.Add(new SequencedNetInput(seq, songInputTime, action, rawValue));
            TotalInputsRecorded++;

            // Bound memory even if BuildBatch is temporarily paused
            int maxKept = InputFrameBatchPacket.MAX_INPUTS_PER_BATCH * 3;
            if (_recentInputs.Count > maxKept)
            {
                _recentInputs.RemoveRange(0, _recentInputs.Count - maxKept);
            }

            return seq;
        }

        public InputFrameBatchPacket BuildBatch(
            double confirmedFrontierTime,
            double redundancyWindowSec = OnlineProtocolConstants.INPUT_REDUNDANCY_WINDOW_SEC)
        {
            double cutoff = confirmedFrontierTime - Math.Max(0.05, redundancyWindowSec);

            int pruneCount = 0;
            while (pruneCount < _recentInputs.Count && _recentInputs[pruneCount].Time < cutoff)
            {
                pruneCount++;
            }

            if (pruneCount > 0)
            {
                _recentInputs.RemoveRange(0, pruneCount);
            }

            var batch = new InputFrameBatchPacket
            {
                SeatId = SeatId,
                BatchSeq = ++_nextBatchSeq,
                Generation = _generation,
                ConfirmedFrontierTime = confirmedFrontierTime,
            };

            // Cap strictly at MAX_INPUTS_PER_BATCH (always keeping the newest inputs if burst exceeded 48)
            int start = Math.Max(0, _recentInputs.Count - InputFrameBatchPacket.MAX_INPUTS_PER_BATCH);
            int count = _recentInputs.Count - start;
            if (count > 0)
            {
                batch.Inputs.Capacity = count;
                for (int i = start; i < _recentInputs.Count; i++)
                {
                    batch.Inputs.Add(_recentInputs[i]);
                }
            }

            TotalBatchesBuilt++;
            return batch;
        }

        /// <summary>
        /// Clears buffered history and bumps Generation on song restart or pause/rewind resume
        /// so late pre-rewind UDP packets are ignored by receivers.
        /// </summary>
        public void ResetForSeekOrResume()
        {
            _recentInputs.Clear();
            _generation++;
            if (_generation == 0) _generation = 1;
            _nextInputSeq = 1;
            _nextBatchSeq = 0;
        }
    }

    /// <summary>
    /// Inbound deduplicating &amp; time-ordered GameInput reassembler for a single remote seat (Phase B).
    /// Handles duplicate rolling-redundancy inputs, out-of-order UDP delivery, pause/rewind generation bumps,
    /// and computes the adaptive playback delay so remote BaseEngine instances never clamp valid hits as misses.
    /// </summary>
    public sealed class RemoteSeatInputReassembler
    {
        public const double MIN_ADAPTIVE_DELAY_SEC = 0.080; // 80 ms floor absorbs batch interval + jitter
        public const double MAX_ADAPTIVE_DELAY_SEC = 0.220; // 220 ms ceiling keeps remote lanes visually crisp
        public const double JITTER_MARGIN_SEC = 0.050;

        private readonly HashSet<uint> _seenSequences = new();
        private readonly Queue<uint> _seenSeqFifo = new();
        private readonly List<SequencedNetInput> _pending = new(64);
        private const int MAX_SEEN_WINDOW = 2048;

        private ushort _currentGeneration;
        private double _confirmedFrontierTime = double.NegativeInfinity;
        private double _lastDrainedInputTime = double.NegativeInfinity;

        public byte SeatId { get; }
        public double ConfirmedFrontierTime => _confirmedFrontierTime;
        public long TotalBatchesReceived { get; private set; }
        public long TotalUniqueInputsReceived { get; private set; }
        public long DuplicateInputsIgnored { get; private set; }
        public long StaleLateInputsDropped { get; private set; }
        public int PendingCount => _pending.Count;

        public RemoteSeatInputReassembler(byte seatId)
        {
            SeatId = seatId;
        }

        /// <summary>
        /// Computes the adaptive playback delay for a remote player given current round-trip ping.
        /// clamp(oneWayRtt + 50ms, 80ms, 220ms).
        /// </summary>
        public static double ComputeAdaptiveDelaySeconds(int rttMs)
        {
            double oneWaySec = Math.Max(0, rttMs) * 0.0005;
            double target = oneWaySec + JITTER_MARGIN_SEC;
            return Math.Clamp(target, MIN_ADAPTIVE_DELAY_SEC, MAX_ADAPTIVE_DELAY_SEC);
        }

        /// <summary>
        /// Ingests an incoming InputFrameBatchPacket. Deduplicates repeats by InputSeq and inserts
        /// unique inputs in ascending (Time, InputSeq) order. Returns count of newly accepted inputs.
        /// </summary>
        public int IngestBatch(InputFrameBatchPacket batch)
        {
            if (batch == null || batch.SeatId != SeatId)
            {
                return 0;
            }

            // Generation handling: newer generation resets buffer cleanly (pause/rewind); older generation is stale
            if (_currentGeneration == 0)
            {
                _currentGeneration = batch.Generation;
            }
            else if (batch.Generation != _currentGeneration)
            {
                short delta = unchecked((short) (batch.Generation - _currentGeneration));
                if (delta > 0)
                {
                    Reset(batch.Generation, double.NegativeInfinity);
                }
                else
                {
                    // Stale pre-rewind UDP packet
                    return 0;
                }
            }

            TotalBatchesReceived++;
            if (batch.ConfirmedFrontierTime > _confirmedFrontierTime)
            {
                _confirmedFrontierTime = batch.ConfirmedFrontierTime;
            }

            int accepted = 0;
            for (int i = 0; i < batch.Inputs.Count; i++)
            {
                var item = batch.Inputs[i];
                if (!_seenSequences.Add(item.InputSeq))
                {
                    DuplicateInputsIgnored++;
                    continue;
                }

                _seenSeqFifo.Enqueue(item.InputSeq);
                while (_seenSeqFifo.Count > MAX_SEEN_WINDOW)
                {
                    _seenSequences.Remove(_seenSeqFifo.Dequeue());
                }

                // Insert sorted by (Time, InputSeq)
                int insertAt = _pending.Count;
                while (insertAt > 0)
                {
                    var prev = _pending[insertAt - 1];
                    if (prev.Time < item.Time || (prev.Time == item.Time && prev.InputSeq < item.InputSeq))
                    {
                        break;
                    }

                    insertAt--;
                }

                _pending.Insert(insertAt, item);
                TotalUniqueInputsReceived++;
                accepted++;
            }

            return accepted;
        }

        /// <summary>
        /// Drains all buffered inputs whose timestamp &lt;= targetEngineTime into <paramref name="destination"/>,
        /// preserving strict monotonic input order required by BaseEngine.QueueInput.
        /// </summary>
        public int DrainInputsUpTo(double targetEngineTime, List<GameInput> destination, double engineCurrentTime = double.NegativeInfinity)
        {
            if (destination == null || _pending.Count == 0)
            {
                return 0;
            }

            int drained = 0;
            int consumed = 0;
            while (consumed < _pending.Count && _pending[consumed].Time <= targetEngineTime)
            {
                var item = _pending[consumed];
                consumed++;

                double clampedTime = item.Time;
                if (clampedTime < _lastDrainedInputTime)
                {
                    clampedTime = _lastDrainedInputTime;
                }

                if (clampedTime < engineCurrentTime)
                {
                    // Drop severely late inputs (>250 ms behind engine) so we never trigger late phantom overstrums;
                    // gently align tiny <150 ms jitter to engineCurrentTime so fret releases / sustains stay clean.
                    if (engineCurrentTime - clampedTime > 0.250)
                    {
                        StaleLateInputsDropped++;
                        continue;
                    }

                    clampedTime = engineCurrentTime;
                }

                _lastDrainedInputTime = clampedTime;
                destination.Add(new GameInput(clampedTime, item.Action, item.RawValue));
                drained++;
            }

            if (consumed > 0)
            {
                _pending.RemoveRange(0, consumed);
            }

            return drained;
        }

        public void Reset(ushort newGeneration = 0, double frontierTime = double.NegativeInfinity)
        {
            _seenSequences.Clear();
            _seenSeqFifo.Clear();
            _pending.Clear();
            if (newGeneration != 0)
            {
                _currentGeneration = newGeneration;
            }

            _confirmedFrontierTime = frontierTime;
            _lastDrainedInputTime = double.NegativeInfinity;
        }
    }
}
