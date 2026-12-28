using System;
using System.Collections.Generic;
using YARG.Core.Networking.Protocol;

namespace YARG.Core.Networking.Audio
{
    /// <summary>
    /// Zero-lookahead 4-bit IMA ADPCM and 16-bit PCM codecs for Phase C 5 ms (240 samples @ 48 kHz)
    /// ultra-low-latency Real Guitar &amp; Vocal UDP audio frames.
    /// IMA ADPCM packs 240 mono samples into 124 bytes (140 B wire packet, ~220 kbps, 0.0 ms codec delay).
    /// </summary>
    public static class LiveAudioCodec
    {
        public const int SAMPLE_RATE = 48000;
        public const int FRAME_SAMPLES = 240; // Exact 5.0 ms @ 48 kHz
        public const int IMA_ADPCM_FRAME_BYTES = 4 + (FRAME_SAMPLES / 2); // 124 bytes
        public const int PCM16_FRAME_BYTES = FRAME_SAMPLES * 2;           // 480 bytes

        private static readonly int[] IndexTable =
        {
            -1, -1, -1, -1, 2, 4, 6, 8,
            -1, -1, -1, -1, 2, 4, 6, 8,
        };

        private static readonly int[] StepTable =
        {
            7, 8, 9, 10, 11, 12, 13, 14, 16, 17, 19, 21, 23, 25, 28, 31,
            34, 37, 41, 45, 50, 55, 60, 66, 73, 80, 88, 97, 107, 118, 130, 143,
            157, 173, 190, 209, 230, 253, 279, 307, 337, 371, 408, 449, 494, 544, 598, 658,
            724, 796, 876, 963, 1060, 1166, 1282, 1411, 1552, 1707, 1878, 2066, 2272, 2499, 2749, 3024,
            3327, 3660, 4026, 4428, 4871, 5358, 5894, 6484, 7132, 7845, 8630, 9493, 10442, 11487, 12635, 13899,
            15289, 16818, 18500, 20350, 22385, 24623, 27086, 29794, 32767,
        };

        /// <summary>
        /// Self-contained per-frame IMA ADPCM encode (carries predictor + stepIndex in 4-byte header
        /// so any dropped UDP packet causes zero permanent state drift on subsequent frames!).
        /// </summary>
        public static byte[] EncodeImaAdpcm(ReadOnlySpan<float> samples, ref int stepIndexState)
        {
            int count = Math.Min(samples.Length, FRAME_SAMPLES);
            byte[] output = new byte[4 + ((count + 1) / 2)];
            int predictor = count > 0 ? FloatToInt16(samples[0]) : 0;
            int stepIndex = Math.Clamp(stepIndexState, 0, 88);

            output[0] = (byte) (predictor & 0xFF);
            output[1] = (byte) ((predictor >> 8) & 0xFF);
            output[2] = (byte) stepIndex;
            output[3] = (byte) count;

            int outByte = 4;
            bool highNibble = false;
            byte currentByte = 0;

            for (int i = 0; i < count; i++)
            {
                int sample = FloatToInt16(samples[i]);
                int step = StepTable[stepIndex];
                int diff = sample - predictor;
                int nibble = 0;

                if (diff < 0)
                {
                    nibble = 8;
                    diff = -diff;
                }

                int delta = step >> 3;
                if (diff >= step)
                {
                    nibble |= 4;
                    diff -= step;
                    delta += step;
                }

                step >>= 1;
                if (diff >= step)
                {
                    nibble |= 2;
                    diff -= step;
                    delta += step;
                }

                step >>= 1;
                if (diff >= step)
                {
                    nibble |= 1;
                    delta += step;
                }

                if ((nibble & 8) != 0)
                {
                    predictor -= delta;
                }
                else
                {
                    predictor += delta;
                }

                predictor = Math.Clamp(predictor, short.MinValue, short.MaxValue);
                stepIndex = Math.Clamp(stepIndex + IndexTable[nibble], 0, 88);

                if (!highNibble)
                {
                    currentByte = (byte) (nibble & 0x0F);
                    highNibble = true;
                }
                else
                {
                    currentByte |= (byte) ((nibble & 0x0F) << 4);
                    output[outByte++] = currentByte;
                    highNibble = false;
                }
            }

            if (highNibble && outByte < output.Length)
            {
                output[outByte] = currentByte;
            }

            stepIndexState = stepIndex;
            return output;
        }

        public static int DecodeImaAdpcm(ReadOnlySpan<byte> payload, Span<float> destination)
        {
            if (payload.Length < 4) return 0;

            int predictor = unchecked((short) (payload[0] | (payload[1] << 8)));
            int stepIndex = Math.Clamp((int) payload[2], 0, 88);
            int sampleCount = Math.Min((int) payload[3], Math.Min(destination.Length, (payload.Length - 4) * 2));

            int inByte = 4;
            bool highNibble = false;
            byte currentByte = 0;

            for (int i = 0; i < sampleCount; i++)
            {
                int nibble;
                if (!highNibble)
                {
                    currentByte = payload[inByte++];
                    nibble = currentByte & 0x0F;
                    highNibble = true;
                }
                else
                {
                    nibble = (currentByte >> 4) & 0x0F;
                    highNibble = false;
                }

                int step = StepTable[stepIndex];
                int delta = step >> 3;
                if ((nibble & 4) != 0) delta += step;
                if ((nibble & 2) != 0) delta += step >> 1;
                if ((nibble & 1) != 0) delta += step >> 2;

                predictor = (nibble & 8) != 0 ? predictor - delta : predictor + delta;
                predictor = Math.Clamp(predictor, short.MinValue, short.MaxValue);
                stepIndex = Math.Clamp(stepIndex + IndexTable[nibble], 0, 88);

                destination[i] = predictor / 32768f;
            }

            return sampleCount;
        }

        public static byte[] EncodePcm16(ReadOnlySpan<float> samples)
        {
            int count = Math.Min(samples.Length, FRAME_SAMPLES);
            byte[] output = new byte[count * 2];
            for (int i = 0; i < count; i++)
            {
                short s = FloatToInt16(samples[i]);
                output[i * 2] = (byte) (s & 0xFF);
                output[i * 2 + 1] = (byte) ((s >> 8) & 0xFF);
            }

            return output;
        }

        public static int DecodePcm16(ReadOnlySpan<byte> payload, Span<float> destination)
        {
            int count = Math.Min(payload.Length / 2, destination.Length);
            for (int i = 0; i < count; i++)
            {
                short s = unchecked((short) (payload[i * 2] | (payload[i * 2 + 1] << 8)));
                destination[i] = s / 32768f;
            }

            return count;
        }

        private static short FloatToInt16(float value)
        {
            float clamped = Math.Clamp(value, -1f, 1f);
            int scaled = (int) Math.Round(clamped * 32767f);
            return (short) Math.Clamp(scaled, short.MinValue, short.MaxValue);
        }
    }

    /// <summary>
    /// Adaptive 10-15 ms jitter ring buffer with smooth exponential Packet Loss Concealment (PLC)
    /// and automatic studio-stem crossfade/ducking gain computation for one remote live audio stream.
    /// Safe for single-producer (network thread) + single-consumer (BASS audio callback) via lightweight lock.
    /// </summary>
    public sealed class LiveAudioJitterBuffer
    {
        private const int RING_CAPACITY_SAMPLES = LiveAudioCodec.FRAME_SAMPLES * 24; // 120 ms hard ring
        private const int TARGET_PREBUFFER_SAMPLES = LiveAudioCodec.FRAME_SAMPLES * 3; // 15 ms smooth start
        private const int MAX_LATENCY_SAMPLES = LiveAudioCodec.FRAME_SAMPLES * 12;     // 60 ms max backlog

        private readonly object _lock = new();
        private readonly float[] _ring = new float[RING_CAPACITY_SAMPLES];
        private readonly float[] _decodeScratch = new float[LiveAudioCodec.FRAME_SAMPLES];
        private readonly float[] _lastGoodFrame = new float[LiveAudioCodec.FRAME_SAMPLES];

        private int _readPos;
        private int _writePos;
        private int _bufferedSamples;
        private bool _primed;
        private int _consecutiveMissingSamples;
        private float _currentStemDuckGain = 1.0f;
        private ushort _lastSeq;
        private bool _hasSeq;

        public long FramesIngested { get; private set; }
        public long FramesDroppedOutOfOrder { get; private set; }
        public long FramesDroppedOverflow { get; private set; }
        public long PlcUnderrunFrames { get; private set; }

        public int BufferedSamples
        {
            get { lock (_lock) return _bufferedSamples; }
        }

        public bool IsStreamHealthy
        {
            get { lock (_lock) return _primed && _consecutiveMissingSamples < LiveAudioCodec.FRAME_SAMPLES * 6; }
        }

        public float CurrentStemDuckGain
        {
            get { lock (_lock) return _currentStemDuckGain; }
        }

        public void Reset()
        {
            lock (_lock)
            {
                _readPos = 0;
                _writePos = 0;
                _bufferedSamples = 0;
                _primed = false;
                _consecutiveMissingSamples = 0;
                _currentStemDuckGain = 1.0f;
                _hasSeq = false;
                Array.Clear(_lastGoodFrame, 0, _lastGoodFrame.Length);
            }
        }

        public void IngestPacket(LiveAudioFramePacket packet)
        {
            if (packet == null || packet.PayloadBytes.Length == 0) return;

            int decoded = packet.Codec == LiveAudioCodecKind.Pcm16
                ? LiveAudioCodec.DecodePcm16(packet.PayloadBytes, _decodeScratch)
                : LiveAudioCodec.DecodeImaAdpcm(packet.PayloadBytes, _decodeScratch);

            if (decoded <= 0) return;

            lock (_lock)
            {
                if (_hasSeq)
                {
                    short delta = unchecked((short) (packet.Sequence - _lastSeq));
                    if (delta <= 0)
                    {
                        FramesDroppedOutOfOrder++;
                        return;
                    }
                }

                _hasSeq = true;
                _lastSeq = packet.Sequence;
                FramesIngested++;

                // Bound backlog to MAX_LATENCY_SAMPLES so a network burst never adds permanent lag
                if (_bufferedSamples + decoded > MAX_LATENCY_SAMPLES)
                {
                    int excess = (_bufferedSamples + decoded) - TARGET_PREBUFFER_SAMPLES;
                    excess = Math.Clamp(excess, 0, _bufferedSamples);
                    _readPos = (_readPos + excess) % RING_CAPACITY_SAMPLES;
                    _bufferedSamples -= excess;
                    FramesDroppedOverflow++;
                }

                for (int i = 0; i < decoded; i++)
                {
                    _ring[_writePos] = _decodeScratch[i];
                    _writePos = (_writePos + 1) % RING_CAPACITY_SAMPLES;
                }

                _bufferedSamples += decoded;
                if (!_primed && _bufferedSamples >= TARGET_PREBUFFER_SAMPLES)
                {
                    _primed = true;
                }
            }
        }

        /// <summary>
        /// Reads <paramref name="destination"/> mono float samples for BASS playback.
        /// Smoothly applies PLC fade-out on short dropouts and updates <paramref name="studioStemGain"/>
        /// so the studio backing stem ducks cleanly during live playback and restores seamlessly on dropout.
        /// </summary>
        public void ReadSamples(
            Span<float> destination,
            LiveAudioListenMode listenMode,
            out float studioStemGain)
        {
            lock (_lock)
            {
                if (listenMode == LiveAudioListenMode.Off)
                {
                    destination.Clear();
                    _currentStemDuckGain = MoveTowards(_currentStemDuckGain, 1.0f, 0.15f);
                    studioStemGain = _currentStemDuckGain;
                    return;
                }

                float liveGain = listenMode == LiveAudioListenMode.Mix50 ? 0.65f : 1.0f;
                float targetStudioDuck = listenMode == LiveAudioListenMode.Mix50 ? 0.50f : 0.08f;

                if (_primed && _bufferedSamples >= destination.Length)
                {
                    for (int i = 0; i < destination.Length; i++)
                    {
                        float s = _ring[_readPos];
                        _readPos = (_readPos + 1) % RING_CAPACITY_SAMPLES;
                        destination[i] = s * liveGain;
                        if (i < _lastGoodFrame.Length)
                        {
                            _lastGoodFrame[i] = s;
                        }
                    }

                    _bufferedSamples -= destination.Length;
                    _consecutiveMissingSamples = 0;
                    _currentStemDuckGain = MoveTowards(_currentStemDuckGain, targetStudioDuck, 0.18f);
                    studioStemGain = _currentStemDuckGain;
                    return;
                }

                // Underrun / dropout PLC: exponentially fade last good frame over ~20 ms (zero clicks!)
                PlcUnderrunFrames++;
                for (int i = 0; i < destination.Length; i++)
                {
                    float decay = MathF.Exp(-(_consecutiveMissingSamples + i) / 360f);
                    float plcSample = _lastGoodFrame[i % _lastGoodFrame.Length] * decay * 0.65f;
                    destination[i] = plcSample * liveGain;
                }

                _consecutiveMissingSamples += destination.Length;
                if (_consecutiveMissingSamples >= LiveAudioCodec.FRAME_SAMPLES * 8) // 40 ms sustained dropout
                {
                    _primed = false;
                    _currentStemDuckGain = MoveTowards(_currentStemDuckGain, 1.0f, 0.12f);
                }

                studioStemGain = _currentStemDuckGain;
            }
        }

        private static float MoveTowards(float current, float target, float maxDelta)
        {
            if (MathF.Abs(target - current) <= maxDelta) return target;
            return current + MathF.Sign(target - current) * maxDelta;
        }
    }

    public readonly struct PeerAudioBroadcastInfo
    {
        public readonly int PeerId;
        public readonly int RttToHostMs;
        public readonly LiveAudioBroadcastFlags BroadcastFlags;

        public PeerAudioBroadcastInfo(int peerId, int rttToHostMs, LiveAudioBroadcastFlags broadcastFlags)
        {
            PeerId = peerId;
            RttToHostMs = rttToHostMs;
            BroadcastFlags = broadcastFlags;
        }
    }

    /// <summary>
    /// Computes per-peer SongStartPacket wall-clock TimelineOffsetMs for Phase C live audio:
    /// - 0 broadcasters -> 0 ms everywhere (Studio Stems Only default).
    /// - 1 broadcaster  -> Performer-Lead Stagger (broadcaster 0 ms, recipients +35..85 ms for 0.0 ms beat alignment).
    /// - 2+ broadcasters -> Stage-Distance Symmetric (0 ms) when one-way latency &lt;= 35 ms,
    ///   otherwise Rhythm-Anchor Stagger (Guitar anchor 0 ms, secondary broadcaster +L, listeners +maxL).
    /// </summary>
    public static class LiveAudioStaggerPlanner
    {
        public const int CAPTURE_AND_MIX_OVERHEAD_MS = 28; // 5ms WASAPI + 15ms jitter + 8ms output
        public const short MIN_RECIPIENT_OFFSET_MS = 35;
        public const short MAX_RECIPIENT_OFFSET_MS = 85;
        public const int SYMMETRIC_STAGE_THRESHOLD_MS = 35;

        public static Dictionary<int, short> ComputePeerTimelineOffsets(IReadOnlyList<PeerAudioBroadcastInfo> peers)
        {
            var result = new Dictionary<int, short>(peers.Count);
            if (peers == null || peers.Count == 0) return result;

            var broadcasters = new List<PeerAudioBroadcastInfo>();
            for (int i = 0; i < peers.Count; i++)
            {
                result[peers[i].PeerId] = 0;
                if (peers[i].BroadcastFlags != LiveAudioBroadcastFlags.None)
                {
                    broadcasters.Add(peers[i]);
                }
            }

            if (broadcasters.Count == 0)
            {
                return result;
            }

            // Estimate one-way path latency between peer A and peer B via Host relay
            int EstimateOneWayAudioMs(PeerAudioBroadcastInfo from, PeerAudioBroadcastInfo to)
            {
                if (from.PeerId == to.PeerId) return 0;
                int netOneWay = (Math.Max(0, from.RttToHostMs) + Math.Max(0, to.RttToHostMs)) / 2;
                return netOneWay + CAPTURE_AND_MIX_OVERHEAD_MS;
            }

            if (broadcasters.Count == 1)
            {
                // Performer-Lead Stagger: broadcaster leads at 0 ms; all recipients delay by +L_audio
                var performer = broadcasters[0];
                result[performer.PeerId] = 0;
                for (int i = 0; i < peers.Count; i++)
                {
                    var p = peers[i];
                    if (p.PeerId == performer.PeerId) continue;
                    int est = EstimateOneWayAudioMs(performer, p);
                    result[p.PeerId] = (short) Math.Clamp(est, MIN_RECIPIENT_OFFSET_MS, MAX_RECIPIENT_OFFSET_MS);
                }

                return result;
            }

            // 2+ Broadcasters: check if regional link allows Stage-Distance Symmetric (<= 35 ms)
            int maxPairLatency = 0;
            for (int a = 0; a < broadcasters.Count; a++)
            {
                for (int b = a + 1; b < broadcasters.Count; b++)
                {
                    maxPairLatency = Math.Max(maxPairLatency, EstimateOneWayAudioMs(broadcasters[a], broadcasters[b]));
                }
            }

            if (maxPairLatency <= SYMMETRIC_STAGE_THRESHOLD_MS)
            {
                // Stage-Distance Symmetric: all broadcasters at 0 ms; non-broadcasting recipients at +L_audio
                for (int i = 0; i < peers.Count; i++)
                {
                    var p = peers[i];
                    if (p.BroadcastFlags != LiveAudioBroadcastFlags.None)
                    {
                        result[p.PeerId] = 0;
                    }
                    else
                    {
                        int worst = 0;
                        for (int b = 0; b < broadcasters.Count; b++)
                        {
                            worst = Math.Max(worst, EstimateOneWayAudioMs(broadcasters[b], p));
                        }

                        result[p.PeerId] = (short) Math.Clamp(worst, MIN_RECIPIENT_OFFSET_MS, MAX_RECIPIENT_OFFSET_MS);
                    }
                }

                return result;
            }

            // Rhythm-Anchor Stagger: Real Guitar broadcaster leads at 0 ms; secondary broadcasters & listeners trail
            PeerAudioBroadcastInfo anchor = broadcasters[0];
            for (int i = 0; i < broadcasters.Count; i++)
            {
                if ((broadcasters[i].BroadcastFlags & LiveAudioBroadcastFlags.RealGuitar) != 0)
                {
                    anchor = broadcasters[i];
                    break;
                }
            }

            result[anchor.PeerId] = 0;
            for (int i = 0; i < peers.Count; i++)
            {
                var p = peers[i];
                if (p.PeerId == anchor.PeerId) continue;
                int est = EstimateOneWayAudioMs(anchor, p);
                result[p.PeerId] = (short) Math.Clamp(est, MIN_RECIPIENT_OFFSET_MS, MAX_RECIPIENT_OFFSET_MS);
            }

            return result;
        }
    }
}
