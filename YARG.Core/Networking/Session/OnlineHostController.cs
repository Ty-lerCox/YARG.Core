using System;
using System.Collections.Generic;
using YARG.Core.Engine;
using YARG.Core.Networking.Audio;
using YARG.Core.Networking.Discovery;
using YARG.Core.Networking.Protocol;
using YARG.Core.Networking.Sync;
using YARG.Core.Networking.Transport;
using YARG.Core.Song;

namespace YARG.Core.Networking.Session
{
    public sealed class OnlineHostController : INetworkTransportListener, IDisposable
    {
        private sealed class ConnectedPeerState
        {
            public readonly NetPeerId PeerId;
            public readonly int PeerBitIndex; // 1..7 (Host is always bit 0)
            public string RemoteEndPoint = string.Empty;
            public Guid ClientInstanceId;
            public string DisplayName = "Guest";
            public string EquippedBadgeId = string.Empty;
            public int LibrarySongCount;
            public byte LibrarySyncPercent;
            public byte LastBroadcastSyncPercent;
            public OnlinePeerActivity Activity = OnlinePeerActivity.InLobby;
            public bool IsReady = true;
            public LiveAudioBroadcastFlags LiveAudioBroadcast = LiveAudioBroadcastFlags.None;
            public OnlinePeerLoadPhase LoadPhase = OnlinePeerLoadPhase.Idle;
            public bool WagerOptIn;
            public long LastClientPauseRequestMs = -60000;
            public readonly List<NetSeatDescriptor> Seats = new();
            public readonly List<SeatLoadStarInfo> LoadStarInfos = new();
            public readonly Queue<byte[]> OutboundBulkQueue = new();
            public bool CompletionReportReceived;

            public ConnectedPeerState(NetPeerId peerId, int peerBitIndex)
            {
                PeerId = peerId;
                PeerBitIndex = peerBitIndex;
            }
        }

        private const double HAPPINESS_FAIL_DRAIN_PER_SEC = 0.05;
        private const long CLIENT_PAUSE_COOLDOWN_MS = 15000;
        private const long LAN_BEACON_INTERVAL_MS = 2000;
        private const int MAX_BULK_CHUNKS_PER_PEER_PER_TICK = 6;
        private const int MAX_INFLIGHT_BULK_PACKETS_PER_PEER = 24;
        public const long DEFAULT_COMPLETION_DEADLINE_MS = 4000;

        private readonly INetworkTransport _transport;
        private readonly Dictionary<NetPeerId, ConnectedPeerState> _peers = new();
        private readonly Dictionary<byte, SeatTelemetrySnapshot> _liveSeatTelemetry = new();
        private readonly Dictionary<byte, FinalSeatScoreSummary> _finalSeatSummaries = new();
        private readonly List<NetSeatDescriptor> _hostSeats = new();
        private readonly List<SeatLoadStarInfo> _hostLoadStarInfos = new();
        private readonly Dictionary<int, short> _plannedPeerTimelineOffsetsMs = new();

        private byte _nextSeatId = 1;
        private ushort _telemetrySeq;
        private long _lastBeaconMs = -10000;
        private long _lastHappinessTickMs;
        private float _bandHappinessAdjustment;
        private bool _bandSongFailedBroadcasted;
        private bool _hostCompletionSubmitted;
        private long _hostCompletionSubmittedAtMs;
        private bool _outcomeFinalizedForActiveRun;
        private int _activeRunTotalUnisonPhrases;
        private int _activeRunTotalBandRevives;
        private string _activeRunSongName = string.Empty;
        private int _activeRunSetlistSongsCompleted = 1;
        private string _activeDynamicTourId = string.Empty;
        private string _activeDynamicTourJson = string.Empty;
        private OnlinePeerActivity _hostActivity = OnlinePeerActivity.InLobby;
        private bool _hostIsReady = true;
        private LiveAudioBroadcastFlags _hostLiveAudioBroadcast = LiveAudioBroadcastFlags.None;

        public OnlineHostController(INetworkTransport transport)
        {
            _transport = transport ?? throw new ArgumentNullException(nameof(transport));
            _transport.SetListener(this);
        }

        public Guid SessionId { get; private set; }
        public string SessionPin { get; private set; } = string.Empty;
        public string HostDisplayName { get; private set; } = "Host";
        public string HostEquippedBadgeId { get; private set; } = string.Empty;
        public int HostLibrarySongCount { get; private set; }
        public OnlineLobbyPhase Phase { get; private set; } = OnlineLobbyPhase.InMenus;
        public OnlinePeerLoadPhase HostLoadPhase { get; private set; } = OnlinePeerLoadPhase.Idle;
        public bool AllowClientPause { get; set; } = true;
        public OnlineWagerMode WagerMode { get; set; } = OnlineWagerMode.HostBacked;
        public bool EnableLanBeacon { get; set; } = true;
        public long CompletionReportDeadlineMs { get; set; } = DEFAULT_COMPLETION_DEADLINE_MS;
        public bool IsRunning => _transport.IsRunning && _transport.IsHost;
        public int LocalPort => _transport.LocalPort;
        public int ConnectedPeerCount => 1 + _peers.Count; // includes Host
        public int RemotePeerCount => _peers.Count;
        public long MonotonicTimeMs => _transport.MonotonicTimeMs;

        public NetworkBandSnapshotPacket BandSnapshot { get; private set; } = new();
        public LobbySongStatePacket CurrentSongState { get; private set; } = new();
        public LoadSongCommandPacket? ActiveRunCommand { get; private set; }
        public SongStartPacket? ActiveSongStart { get; private set; }
        public LibraryIntersectionEngine LibraryIntersection { get; } = new();
        public UnisonNetTracker UnisonTracker { get; } = new();

        public int AuthoritativeBandScore { get; private set; }
        public float AuthoritativeBandStars { get; private set; }
        public float AuthoritativeBandHappiness { get; private set; } = 1.0f;
        public int AuthoritativeBandMultiplier { get; private set; } = 1;
        public int[] AuthoritativeBandStarThresholds { get; private set; } = new int[6];

        public IReadOnlyDictionary<byte, SeatTelemetrySnapshot> LiveSeatTelemetry => _liveSeatTelemetry;

        // Events for Unity runtime / test harness integration
        public event Action<LobbyStatePacket>? OnLobbyStateChanged;
        public event Action<NetPeerId, string>? OnPeerJoined;
        public event Action<NetPeerId, NetDisconnectReason, string>? OnPeerLeft;
        public event Action<int>? OnLibraryIntersectionUpdated;
        public event Action<SongStartPacket>? OnAuthoritativeSongStart;
        public event Action<PlayerTelemetryPacket>? OnTelemetryUpdated;
        public event Action<InputFrameBatchPacket>? OnRemoteInputBatchReceived;
        public event Action<LiveAudioFramePacket>? OnRemoteLiveAudioFrameReceived;
        public event Action<BandCriticalEventPacket>? OnCriticalEvent;
        public event Action<PauseStatePacket>? OnPauseStateChanged;
        public event Action<SongOutcomePacket>? OnAllPeersSongCompleted;
        public event Action<string, bool>? OnNotice;
        public event Action<SongSuggestionPacket>? OnSongSuggested;

        public bool StartHosting(
            int port,
            string hostDisplayName,
            string hostBadgeId,
            NetworkBandSnapshotPacket initialBandSnapshot,
            string? customPin = null)
        {
            SessionId = Guid.NewGuid();
            SessionPin = string.IsNullOrWhiteSpace(customPin)
                ? NetworkEndpointDetector.GenerateSessionPin(6)
                : NetworkEndpointDetector.NormalizePin(customPin);
            HostDisplayName = string.IsNullOrWhiteSpace(hostDisplayName) ? "Host" : hostDisplayName.Trim();
            HostEquippedBadgeId = hostBadgeId ?? string.Empty;
            BandSnapshot = initialBandSnapshot ?? new NetworkBandSnapshotPacket { BandName = "Online Band" };
            Phase = OnlineLobbyPhase.InMenus;
            HostLoadPhase = OnlinePeerLoadPhase.Idle;
            _peers.Clear();
            _liveSeatTelemetry.Clear();
            _finalSeatSummaries.Clear();
            LibraryIntersection.Clear();
            UnisonTracker.Reset();

            string ticket = OnlineProtocolConstants.CONNECTION_PREFIX + SessionPin;
            bool ok = _transport.StartHost(port, OnlineProtocolConstants.MAX_CONNECTED_PEERS - 1, ticket);
            if (ok)
            {
                BroadcastLobbyState();
            }

            return ok;
        }

        public void StopHosting()
        {
            _transport.Stop();
            _peers.Clear();
            _liveSeatTelemetry.Clear();
            _finalSeatSummaries.Clear();
            LibraryIntersection.Clear();
            Phase = OnlineLobbyPhase.InMenus;
            HostLoadPhase = OnlinePeerLoadPhase.Idle;
            _hostCompletionSubmitted = false;
            _hostCompletionSubmittedAtMs = 0;
            _outcomeFinalizedForActiveRun = false;
            ActiveRunCommand = null;
            ActiveSongStart = null;
            _activeDynamicTourId = string.Empty;
            _activeDynamicTourJson = string.Empty;
        }

        public void Dispose() => StopHosting();

        public void Tick()
        {
            if (!IsRunning)
            {
                return;
            }

            _transport.PollEvents();
            DrainOutboundBulkQueues();

            long now = _transport.MonotonicTimeMs;
            if (EnableLanBeacon && Phase == OnlineLobbyPhase.InMenus && now - _lastBeaconMs >= LAN_BEACON_INTERVAL_MS)
            {
                _lastBeaconMs = now;
                byte[] beacon = OnlinePacketCodec.EncodeLanBeacon(
                    LocalPort,
                    BandSnapshot.BandName,
                    HostDisplayName,
                    (byte) ConnectedPeerCount,
                    (byte) OnlineProtocolConstants.MAX_CONNECTED_PEERS,
                    (byte) Math.Clamp(BandSnapshot.CurrentEra, 1, 4),
                    !string.IsNullOrEmpty(SessionPin));
                _transport.SendLanBeacon(beacon, NetworkEndpointDetector.DEFAULT_LAN_BEACON_PORT);
            }

            if (Phase == OnlineLobbyPhase.InGameplay && ActiveRunCommand != null)
            {
                UpdateBandHappinessDrain(now);
                if (_hostCompletionSubmitted &&
                    !_outcomeFinalizedForActiveRun &&
                    now - _hostCompletionSubmittedAtMs >= CompletionReportDeadlineMs)
                {
                    TryFinalizeSongOutcome(forceSynthesizeMissingPeers: true);
                }
            }
        }

        public static bool IsVocalSeat(NetSeatDescriptor? seat) =>
            seat != null &&
            (seat.GameMode == GameMode.Vocals ||
             seat.Instrument == Instrument.Vocals ||
             seat.Instrument == Instrument.Harmony ||
             seat.Instrument == Instrument.PartyVocals);

        private int CountHostVocalSeats()
        {
            int count = 0;
            for (int i = 0; i < _hostSeats.Count; i++)
            {
                if (IsVocalSeat(_hostSeats[i])) count++;
            }
            return count;
        }

        private int CountRemoteVocalSeats(NetPeerId? excludePeer)
        {
            int count = 0;
            foreach (var p in _peers.Values)
            {
                if (excludePeer.HasValue && p.PeerId == excludePeer.Value) continue;
                for (int i = 0; i < p.Seats.Count; i++)
                {
                    if (IsVocalSeat(p.Seats[i])) count++;
                }
            }
            return count;
        }

        public void SetHostSeats(IReadOnlyList<NetSeatDescriptor> seats)
        {
            _hostSeats.Clear();
            int existingRemoteVocals = CountRemoteVocalSeats(excludePeer: null);
            int acceptedHostVocals = 0;
            bool rejectedExcessVocal = false;

            for (int i = 0; i < seats.Count && _hostSeats.Count < OnlineProtocolConstants.MAX_TOTAL_SEATS; i++)
            {
                var copy = seats[i].Clone();
                if (IsVocalSeat(copy))
                {
                    if (existingRemoteVocals + acceptedHostVocals >= OnlineProtocolConstants.MAX_SIMULTANEOUS_VOCALISTS)
                    {
                        rejectedExcessVocal = true;
                        continue;
                    }
                    acceptedHostVocals++;
                }

                copy.OwnerPeerId = NetPeerId.Host.Value;
                if (copy.SeatId == 0)
                {
                    copy.SeatId = AllocateSeatId();
                }

                _hostSeats.Add(copy);
            }

            if (rejectedExcessVocal)
            {
                OnNotice?.Invoke(OnlineProtocolConstants.MAX_VOCALISTS_NOTICE, true);
            }

            BroadcastLobbyState();
        }

        public void SetHostLibrary(IReadOnlyList<LibraryManifestEntry> entries)
        {
            HostLibrarySongCount = entries?.Count ?? 0;
            LibraryIntersection.SetPeerLibrary(NetPeerId.Host.Value, 0, entries ?? Array.Empty<LibraryManifestEntry>());
            BroadcastSharedLibrarySummary();
            BroadcastLobbyState();
        }

        public void UpdateBandSnapshot(NetworkBandSnapshotPacket snapshot)
        {
            BandSnapshot = snapshot ?? new NetworkBandSnapshotPacket();
            byte[] encoded = OnlinePacketCodec.Encode(OnlinePacketType.NetworkBandSnapshot, BandSnapshot.Serialize);
            _transport.Broadcast(encoded, NetChannel.ControlReliable);
        }

        public void SetActiveDynamicTourSnapshot(string tourId, string? snapshotJson)
        {
            string cleanId = tourId ?? string.Empty;
            string cleanJson = snapshotJson ?? string.Empty;
            if (string.Equals(_activeDynamicTourId, cleanId, StringComparison.Ordinal) &&
                string.Equals(_activeDynamicTourJson, cleanJson, StringComparison.Ordinal))
            {
                return;
            }

            _activeDynamicTourId = cleanId;
            _activeDynamicTourJson = cleanJson;
            if (string.IsNullOrEmpty(cleanId) || string.IsNullOrEmpty(cleanJson))
            {
                return;
            }

            var packets = BuildDynamicTourChunkPackets(cleanId, cleanJson);
            foreach (var peer in _peers.Values)
            {
                for (int i = 0; i < packets.Count; i++)
                {
                    peer.OutboundBulkQueue.Enqueue(packets[i]);
                }
            }

            DrainOutboundBulkQueues();
        }

        public void SetHostActivity(OnlinePeerActivity activity, bool? isReady = null, LiveAudioBroadcastFlags? liveAudioBroadcast = null)
        {
            bool ready = isReady ?? _hostIsReady;
            var audioFlags = liveAudioBroadcast ?? _hostLiveAudioBroadcast;
            if (_hostActivity == activity && _hostIsReady == ready && _hostLiveAudioBroadcast == audioFlags)
            {
                return;
            }

            _hostActivity = activity;
            _hostIsReady = ready;
            _hostLiveAudioBroadcast = audioFlags;
            for (int i = 0; i < _hostSeats.Count; i++)
            {
                _hostSeats[i].IsReady = ready;
            }

            BroadcastLobbyState();
        }

        public void SetHostLiveAudioBroadcast(LiveAudioBroadcastFlags flags) =>
            SetHostActivity(_hostActivity, _hostIsReady, flags);

        private static List<byte[]> BuildDynamicTourChunkPackets(string tourId, string json)
        {
            byte[] utf8 = System.Text.Encoding.UTF8.GetBytes(json);
            int chunkSize = DynamicTourSnapshotChunkPacket.MAX_CHUNK_BYTES;
            int total = Math.Max(1, (utf8.Length + chunkSize - 1) / chunkSize);
            var list = new List<byte[]>(total);
            for (int i = 0; i < total; i++)
            {
                int offset = i * chunkSize;
                int len = Math.Min(chunkSize, utf8.Length - offset);
                byte[] slice = new byte[len];
                if (len > 0) Buffer.BlockCopy(utf8, offset, slice, 0, len);
                var pkt = new DynamicTourSnapshotChunkPacket
                {
                    TourId = tourId,
                    ChunkIndex = (ushort) i,
                    TotalChunks = (ushort) total,
                    PayloadBytes = slice,
                };
                list.Add(OnlinePacketCodec.Encode(OnlinePacketType.DynamicTourSnapshotChunk, pkt.Serialize));
            }

            return list;
        }

        public void SetPlannedPeerTimelineOffsetMs(int peerId, short offsetMs)
        {
            _plannedPeerTimelineOffsetsMs[peerId] = offsetMs;
        }

        public void SelectLobbySong(
            HashWrapper songHash,
            string title,
            string artist,
            float songSpeed,
            sbyte transposeSemitones,
            byte noFailMode,
            bool isTourGigSong,
            bool enterDifficultySelect = true)
        {
            var ownership = LibraryIntersection.EvaluateHostSong(songHash);
            CurrentSongState = new LobbySongStatePacket
            {
                HasSong = true,
                SongHash = songHash,
                SongTitle = title ?? string.Empty,
                SongArtist = artist ?? string.Empty,
                SongSpeed = Math.Clamp(songSpeed, 0.1f, 5.0f),
                TransposeSemitones = (sbyte) Math.Clamp((int) transposeSemitones, -6, 6),
                NoFailMode = noFailMode,
                PeerOwnershipMask = ownership.PeerOwnershipMask,
                AlternateChartMask = ownership.AlternateChartMask,
                IsTourGigSong = isTourGigSong,
            };

            if (enterDifficultySelect)
            {
                Phase = OnlineLobbyPhase.DifficultySelect;
            }

            BroadcastSongState();
            BroadcastLobbyState();
        }

        public void UpdateSongSettings(float songSpeed, sbyte transposeSemitones, byte noFailMode)
        {
            CurrentSongState.SongSpeed = Math.Clamp(songSpeed, 0.1f, 5.0f);
            CurrentSongState.TransposeSemitones = (sbyte) Math.Clamp((int) transposeSemitones, -6, 6);
            CurrentSongState.NoFailMode = noFailMode;
            BroadcastSongState();
        }

        public bool CanStartSelectedSong(out string blockingReason)
        {
            if (!CurrentSongState.HasSong)
            {
                blockingReason = "No song selected.";
                return false;
            }

            var ownership = LibraryIntersection.EvaluateHostSong(CurrentSongState.SongHash);
            if (!ownership.AllPeersHaveSong && _peers.Count > 0)
            {
                blockingReason = $"Not all players have this song ({ownership.HaveExactCount}/{ownership.TotalPeerCount}).";
                return false;
            }

            int totalSeats = _hostSeats.Count;
            foreach (var p in _peers.Values) totalSeats += p.Seats.Count;
            if (totalSeats == 0)
            {
                blockingReason = "At least one player must be seated.";
                return false;
            }

            blockingReason = string.Empty;
            return true;
        }

        public LoadSongCommandPacket BeginLoadingSong(
            bool forceNoSafetyNet,
            bool rowdyCrowd,
            byte vocalChartSelection,
            string activeGigId = "",
            int setlistSongsCompleted = 1)
        {
            var cmd = new LoadSongCommandPacket
            {
                RunId = Guid.NewGuid(),
                SongHash = CurrentSongState.SongHash,
                SongSpeed = CurrentSongState.SongSpeed,
                TransposeSemitones = CurrentSongState.TransposeSemitones,
                NoFailMode = forceNoSafetyNet ? (byte) 0 : CurrentSongState.NoFailMode,
                ForceNoSafetyNet = forceNoSafetyNet,
                RowdyCrowd = rowdyCrowd,
                VocalChartSelection = vocalChartSelection,
                IsTourGigSong = CurrentSongState.IsTourGigSong,
                ActiveGigId = activeGigId ?? string.Empty,
            };

            ActiveRunCommand = cmd;
            ActiveSongStart = null;
            Phase = OnlineLobbyPhase.LoadingSong;
            HostLoadPhase = OnlinePeerLoadPhase.LoadingAssets;
            _hostLoadStarInfos.Clear();
            _liveSeatTelemetry.Clear();
            _finalSeatSummaries.Clear();
            _hostCompletionSubmitted = false;
            _hostCompletionSubmittedAtMs = 0;
            _outcomeFinalizedForActiveRun = false;
            _bandHappinessAdjustment = 0f;
            _bandSongFailedBroadcasted = false;
            _activeRunTotalBandRevives = 0;
            _activeRunSongName = CurrentSongState.SongTitle;
            _activeRunSetlistSongsCompleted = Math.Max(1, setlistSongsCompleted);
            AuthoritativeBandScore = 0;
            AuthoritativeBandStars = 0f;
            AuthoritativeBandHappiness = 1.0f;
            AuthoritativeBandMultiplier = 1;

            foreach (var peer in _peers.Values)
            {
                peer.LoadPhase = OnlinePeerLoadPhase.LoadingAssets;
                peer.LoadStarInfos.Clear();
                peer.CompletionReportReceived = false;
            }

            byte[] encoded = OnlinePacketCodec.Encode(OnlinePacketType.LoadSongCommand, cmd.Serialize);
            _transport.Broadcast(encoded, NetChannel.ControlReliable);
            BroadcastLobbyState();
            return cmd;
        }

        public void SetHostLoadPhase(OnlinePeerLoadPhase loadPhase, IReadOnlyList<SeatLoadStarInfo>? seatStars = null)
        {
            HostLoadPhase = loadPhase;
            if (seatStars != null)
            {
                _hostLoadStarInfos.Clear();
                for (int i = 0; i < seatStars.Count; i++) _hostLoadStarInfos.Add(seatStars[i]);
            }

            BroadcastLobbyState();
            TryReleaseStartBarrier();
        }

        private void TryReleaseStartBarrier()
        {
            if (Phase != OnlineLobbyPhase.LoadingSong || ActiveRunCommand == null || ActiveSongStart != null)
            {
                return;
            }

            if (HostLoadPhase != OnlinePeerLoadPhase.ReadyToStart)
            {
                return;
            }

            int maxRttMs = 0;
            foreach (var p in _peers.Values)
            {
                if (p.LoadPhase != OnlinePeerLoadPhase.ReadyToStart)
                {
                    return;
                }

                maxRttMs = Math.Max(maxRttMs, _transport.GetRttMs(p.PeerId));
            }

            // Compute exact full-band star score thresholds across ALL local + remote seats
            var allSeatThresholds = new List<OnlineSeatStarThresholds>();
            short maxTimelineOffsetMs = 0;

            var startPacket = new SongStartPacket
            {
                RunId = ActiveRunCommand.RunId,
                BaseStartServerMonoMs = _transport.MonotonicTimeMs + Math.Max(250, maxRttMs + 120),
            };

            // Compute automatic Phase C Performer-Lead / Rhythm-Anchor timeline offsets when live audio broadcast is opted in
            var audioInfos = new List<PeerAudioBroadcastInfo>(1 + _peers.Count)
            {
                new(NetPeerId.Host.Value, 0, _hostLiveAudioBroadcast),
            };
            foreach (var p in _peers.Values)
            {
                audioInfos.Add(new PeerAudioBroadcastInfo(p.PeerId.Value, _transport.GetRttMs(p.PeerId), p.LiveAudioBroadcast));
            }

            var plannedOffsets = LiveAudioStaggerPlanner.ComputePeerTimelineOffsets(audioInfos);

            short hostOffset = _plannedPeerTimelineOffsetsMs.TryGetValue(NetPeerId.Host.Value, out var ho)
                ? ho
                : (plannedOffsets.TryGetValue(NetPeerId.Host.Value, out var autoHo) ? autoHo : (short) 0);
            maxTimelineOffsetMs = Math.Max(maxTimelineOffsetMs, hostOffset);
            startPacket.PeerTimelineOffsets.Add(new PeerTimelineOffsetEntry(NetPeerId.Host.Value, hostOffset));

            foreach (var p in _peers.Values)
            {
                short pOff = _plannedPeerTimelineOffsetsMs.TryGetValue(p.PeerId.Value, out var po)
                    ? po
                    : (plannedOffsets.TryGetValue(p.PeerId.Value, out var autoPo) ? autoPo : (short) 0);
                maxTimelineOffsetMs = Math.Max(maxTimelineOffsetMs, pOff);
                startPacket.PeerTimelineOffsets.Add(new PeerTimelineOffsetEntry(p.PeerId.Value, pOff));
            }

            UnisonTracker.Reset(maxTimelineOffsetMs / 1000.0);

            for (int i = 0; i < _hostLoadStarInfos.Count; i++)
            {
                var info = _hostLoadStarInfos[i];
                allSeatThresholds.Add(new OnlineSeatStarThresholds(info.StarThresholds, info.StarPowerPresence));
                UnisonTracker.RegisterSeatPhrases(info.SeatId, info.UnisonPhraseStartTicks);
                if (info.CapoDrop > 0)
                {
                    startPacket.SeatCapoDrops.Add(new SeatCapoEntry(info.SeatId, info.CapoDrop));
                    for (int s = 0; s < _hostSeats.Count; s++)
                    {
                        if (_hostSeats[s].SeatId == info.SeatId) _hostSeats[s].CapoDrop = info.CapoDrop;
                    }
                }
            }

            foreach (var p in _peers.Values)
            {
                for (int i = 0; i < p.LoadStarInfos.Count; i++)
                {
                    var info = p.LoadStarInfos[i];
                    allSeatThresholds.Add(new OnlineSeatStarThresholds(info.StarThresholds, info.StarPowerPresence));
                    UnisonTracker.RegisterSeatPhrases(info.SeatId, info.UnisonPhraseStartTicks);
                    if (info.CapoDrop > 0)
                    {
                        startPacket.SeatCapoDrops.Add(new SeatCapoEntry(info.SeatId, info.CapoDrop));
                        for (int s = 0; s < p.Seats.Count; s++)
                        {
                            if (p.Seats[s].SeatId == info.SeatId) p.Seats[s].CapoDrop = info.CapoDrop;
                        }
                    }
                }
            }

            AuthoritativeBandStarThresholds = EngineManager.ComputeBandStarScoreCutoffs(allSeatThresholds);
            startPacket.AuthoritativeBandStarThresholds = AuthoritativeBandStarThresholds;
            _activeRunTotalUnisonPhrases = UnisonTracker.TotalPhrases;

            ActiveSongStart = startPacket;
            Phase = OnlineLobbyPhase.InGameplay;
            _lastHappinessTickMs = _transport.MonotonicTimeMs;

            byte[] encoded = OnlinePacketCodec.Encode(OnlinePacketType.SongStart, startPacket.Serialize);
            _transport.Broadcast(encoded, NetChannel.CriticalEvent);
            BroadcastLobbyState();
            OnAuthoritativeSongStart?.Invoke(startPacket);
        }

        public void SubmitHostTelemetry(IReadOnlyList<SeatTelemetrySnapshot> hostSnapshots)
        {
            if (Phase != OnlineLobbyPhase.InGameplay)
            {
                return;
            }

            for (int i = 0; i < hostSnapshots.Count; i++)
            {
                _liveSeatTelemetry[hostSnapshots[i].SeatId] = hostSnapshots[i];
            }

            RecomputeBandAggregatesAndBroadcast();
        }

        public void SubmitHostCriticalEvent(BandCriticalEventPacket evt)
        {
            ProcessCriticalEvent(NetPeerId.Host, evt);
        }

        public void SubmitHostInputBatch(InputFrameBatchPacket batch)
        {
            if (Phase != OnlineLobbyPhase.InGameplay || batch == null)
            {
                return;
            }

            byte[] encoded = OnlinePacketCodec.Encode(OnlinePacketType.InputFrameBatch, batch.Serialize);
            _transport.Broadcast(encoded, NetChannel.UnreliableFast);
        }

        public void SubmitHostLiveAudioFrame(LiveAudioFramePacket frame)
        {
            if (Phase != OnlineLobbyPhase.InGameplay || frame == null || frame.PayloadBytes.Length == 0)
            {
                return;
            }

            byte[] encoded = OnlinePacketCodec.Encode(OnlinePacketType.LiveAudioFrame, frame.Serialize);
            _transport.Broadcast(encoded, NetChannel.UnreliableFast);
        }

        public int GetPeerRttMs(int peerId)
        {
            if (peerId == NetPeerId.Host.Value) return 0;
            var id = new NetPeerId(peerId);
            return _peers.ContainsKey(id) ? _transport.GetRttMs(id) : 0;
        }

        public void HostPauseSong(double songTime)
        {
            if (Phase != OnlineLobbyPhase.InGameplay)
            {
                return;
            }

            var pkt = new PauseStatePacket
            {
                Action = PauseActionKind.Pause,
                InitiatorPeerId = NetPeerId.Host.Value,
                InitiatorName = HostDisplayName,
                PauseSongTime = songTime,
                ResumeAtServerMonoMs = 0,
            };
            BroadcastPauseState(pkt);
        }

        public void HostResumeSong(double songTime)
        {
            if (Phase != OnlineLobbyPhase.InGameplay)
            {
                return;
            }

            int maxRtt = 0;
            foreach (var p in _peers.Values) maxRtt = Math.Max(maxRtt, _transport.GetRttMs(p.PeerId));

            var pkt = new PauseStatePacket
            {
                Action = PauseActionKind.ResumeCountdown,
                InitiatorPeerId = NetPeerId.Host.Value,
                InitiatorName = HostDisplayName,
                PauseSongTime = songTime,
                ResumeAtServerMonoMs = _transport.MonotonicTimeMs + Math.Max(300, maxRtt + 150),
            };
            BroadcastPauseState(pkt);
        }

        public void HostAbortToMenu(string reason = "Host returned to lobby.")
        {
            Phase = OnlineLobbyPhase.InMenus;
            ActiveRunCommand = null;
            ActiveSongStart = null;
            var pkt = new PauseStatePacket
            {
                Action = PauseActionKind.AbortToMenu,
                InitiatorPeerId = NetPeerId.Host.Value,
                InitiatorName = HostDisplayName,
            };
            BroadcastPauseState(pkt);
            BroadcastNotice(reason, isWarning: false);
            BroadcastLobbyState();
        }

        public void SubmitHostSongCompletion(IReadOnlyList<FinalSeatScoreSummary> hostResults)
        {
            if (ActiveRunCommand == null)
            {
                return;
            }

            for (int i = 0; i < hostResults.Count; i++)
            {
                _finalSeatSummaries[hostResults[i].SeatId] = hostResults[i];
            }

            _hostCompletionSubmitted = true;
            _hostCompletionSubmittedAtMs = _transport.MonotonicTimeMs;
            TryFinalizeSongOutcome(forceSynthesizeMissingPeers: false);
        }

        public void BroadcastTourGigResult(TourGigResultPacket result)
        {
            byte[] encoded = OnlinePacketCodec.Encode(OnlinePacketType.TourGigResult, result.Serialize);
            _transport.Broadcast(encoded, NetChannel.ControlReliable);
        }

        public void BroadcastNotice(string message, bool isWarning)
        {
            var pkt = new NoticeToastPacket { IsWarning = isWarning, Message = message ?? string.Empty };
            byte[] encoded = OnlinePacketCodec.Encode(OnlinePacketType.NoticeToast, pkt.Serialize);
            _transport.Broadcast(encoded, NetChannel.ControlReliable);
            OnNotice?.Invoke(pkt.Message, pkt.IsWarning);
        }

        private void SendNoticeToPeer(NetPeerId peer, string message, bool isWarning)
        {
            var pkt = new NoticeToastPacket { IsWarning = isWarning, Message = message ?? string.Empty };
            byte[] encoded = OnlinePacketCodec.Encode(OnlinePacketType.NoticeToast, pkt.Serialize);
            _transport.Send(peer, encoded, NetChannel.ControlReliable);
        }

        public List<NetSeatDescriptor> GetAllSeatsSnapshot()
        {
            var all = new List<NetSeatDescriptor>(_hostSeats.Count + _peers.Count * 2);
            for (int i = 0; i < _hostSeats.Count; i++) all.Add(_hostSeats[i].Clone());
            foreach (var p in _peers.Values)
            {
                for (int i = 0; i < p.Seats.Count; i++) all.Add(p.Seats[i].Clone());
            }

            return all;
        }

        public List<NetSeatDescriptor> GetRemoteSeatsSnapshot()
        {
            var remote = new List<NetSeatDescriptor>();
            foreach (var p in _peers.Values)
            {
                for (int i = 0; i < p.Seats.Count; i++) remote.Add(p.Seats[i].Clone());
            }

            return remote;
        }

        private void RecomputeBandAggregatesAndBroadcast()
        {
            int bandScore = 0;
            int activeSpCount = 0;
            float happinessSum = 0f;
            int seatCount = 0;
            double maxSongTimeSec = 0.0;

            var outPkt = new PlayerTelemetryPacket
            {
                Sequence = ++_telemetrySeq,
            };

            foreach (var snap in _liveSeatTelemetry.Values)
            {
                bandScore += snap.PersonalScore + snap.PersonalBandBonusScore;
                if ((snap.Flags & TelemetryFlags.IsStarPowerActive) != 0)
                {
                    activeSpCount++;
                }

                happinessSum += snap.Happiness;
                seatCount++;
                maxSongTimeSec = Math.Max(maxSongTimeSec, snap.SongInputTimeMs / 1000.0);
                outPkt.Seats.Add(snap);
            }

            AuthoritativeBandScore = bandScore;
            AuthoritativeBandStars = ComputeBandStars(bandScore, AuthoritativeBandStarThresholds);
            AuthoritativeBandMultiplier = EngineManager.GetBandMultiplier(activeSpCount);

            float avgHappiness = seatCount > 0 ? (happinessSum / seatCount) - _bandHappinessAdjustment : 1.0f;
            AuthoritativeBandHappiness = Math.Clamp(avgHappiness, 0f, 1f);

            outPkt.AuthoritativeBandScore = AuthoritativeBandScore;
            outPkt.AuthoritativeBandStars = AuthoritativeBandStars;
            outPkt.AuthoritativeBandHappinessByte = (byte) Math.Clamp((int) Math.Round(AuthoritativeBandHappiness * 255f), 0, 255);
            outPkt.ActiveBandMultiplier = (byte) Math.Clamp(AuthoritativeBandMultiplier, 1, 16);

            UnisonTracker.ExpireStalePhrases(maxSongTimeSec);

            byte[] encoded = OnlinePacketCodec.Encode(OnlinePacketType.PlayerTelemetry, outPkt.Serialize);
            _transport.Broadcast(encoded, NetChannel.StateSequenced);
            OnTelemetryUpdated?.Invoke(outPkt);

            bool noFailActive = ActiveRunCommand != null && !ActiveRunCommand.ForceNoSafetyNet && ActiveRunCommand.NoFailMode != 0;
            if (!noFailActive && !_bandSongFailedBroadcasted && seatCount > 0 && AuthoritativeBandHappiness <= 0.0001f)
            {
                _bandSongFailedBroadcasted = true;
                var failEvt = new BandCriticalEventPacket
                {
                    Kind = BandCriticalEventKind.BandSongFailed,
                    SeatId = 0,
                    SongInputTime = maxSongTimeSec,
                };
                byte[] failBytes = OnlinePacketCodec.Encode(OnlinePacketType.BandCriticalEvent, failEvt.Serialize);
                _transport.Broadcast(failBytes, NetChannel.CriticalEvent);
                OnCriticalEvent?.Invoke(failEvt);
            }
        }

        private void UpdateBandHappinessDrain(long nowMs)
        {
            if (ActiveRunCommand == null)
            {
                return;
            }

            bool noFailActive = !ActiveRunCommand.ForceNoSafetyNet && ActiveRunCommand.NoFailMode != 0;
            if (noFailActive)
            {
                _lastHappinessTickMs = nowMs;
                return;
            }

            bool anySeatFailed = false;
            foreach (var snap in _liveSeatTelemetry.Values)
            {
                if ((snap.Flags & TelemetryFlags.IsFailed) != 0)
                {
                    anySeatFailed = true;
                    break;
                }
            }

            long dtMs = Math.Max(0, nowMs - _lastHappinessTickMs);
            _lastHappinessTickMs = nowMs;

            if (anySeatFailed && dtMs > 0)
            {
                _bandHappinessAdjustment = Math.Min(1.0f, _bandHappinessAdjustment + (float) (HAPPINESS_FAIL_DRAIN_PER_SEC * (dtMs / 1000.0)));
            }
        }

        private void ProcessCriticalEvent(NetPeerId senderPeer, BandCriticalEventPacket evt)
        {
            switch (evt.Kind)
            {
                case BandCriticalEventKind.StarPowerToggle:
                {
                    // Relay SP toggle immediately to all other peers so BandBonusTimeline updates retroactively
                    byte[] relay = OnlinePacketCodec.Encode(OnlinePacketType.BandCriticalEvent, evt.Serialize);
                    _transport.Broadcast(relay, NetChannel.CriticalEvent, exclude: senderPeer);
                    OnCriticalEvent?.Invoke(evt);

                    // If activating SP while any seat is failed (and NoFail is OFF), trigger authoritative BandReviveBroadcast!
                    bool noFailActive = ActiveRunCommand != null && !ActiveRunCommand.ForceNoSafetyNet && ActiveRunCommand.NoFailMode != 0;
                    if (!noFailActive && evt.ParamInt != 0 && AnySeatCurrentlyFailed())
                    {
                        TriggerBandRevive(evt.SeatId, evt.SongInputTime);
                    }

                    break;
                }

                case BandCriticalEventKind.UnisonPhraseHit:
                {
                    bool completed = UnisonTracker.RecordPhraseHit((uint) evt.ParamInt, evt.SeatId, evt.SongInputTime);
                    if (completed)
                    {
                        var awarded = new BandCriticalEventPacket
                        {
                            Kind = BandCriticalEventKind.UnisonAwarded,
                            SeatId = evt.SeatId,
                            SongInputTime = evt.SongInputTime,
                            ParamInt = evt.ParamInt,
                        };
                        byte[] encoded = OnlinePacketCodec.Encode(OnlinePacketType.BandCriticalEvent, awarded.Serialize);
                        _transport.Broadcast(encoded, NetChannel.CriticalEvent);
                        OnCriticalEvent?.Invoke(awarded);
                    }

                    break;
                }

                case BandCriticalEventKind.PlayerFailed:
                {
                    bool noFailActive = ActiveRunCommand != null && !ActiveRunCommand.ForceNoSafetyNet && ActiveRunCommand.NoFailMode != 0;
                    if (noFailActive)
                    {
                        break;
                    }

                    if (_liveSeatTelemetry.TryGetValue(evt.SeatId, out var snap))
                    {
                        snap.Flags |= TelemetryFlags.IsFailed;
                        snap.HappinessByte = 0;
                        _liveSeatTelemetry[evt.SeatId] = snap;
                    }

                    byte[] relay = OnlinePacketCodec.Encode(OnlinePacketType.BandCriticalEvent, evt.Serialize);
                    _transport.Broadcast(relay, NetChannel.CriticalEvent, exclude: senderPeer);
                    OnCriticalEvent?.Invoke(evt);
                    break;
                }

                case BandCriticalEventKind.StarPowerReviveRequest:
                {
                    TriggerBandRevive(evt.SeatId, evt.SongInputTime);
                    break;
                }
            }
        }

        private bool AnySeatCurrentlyFailed()
        {
            foreach (var snap in _liveSeatTelemetry.Values)
            {
                if ((snap.Flags & TelemetryFlags.IsFailed) != 0)
                {
                    return true;
                }
            }

            return false;
        }

        private void TriggerBandRevive(byte saviorSeatId, double songInputTime)
        {
            _bandHappinessAdjustment = 0f;
            _activeRunTotalBandRevives++;

            var keys = new List<byte>(_liveSeatTelemetry.Keys);
            for (int i = 0; i < keys.Count; i++)
            {
                var snap = _liveSeatTelemetry[keys[i]];
                if ((snap.Flags & TelemetryFlags.IsFailed) != 0)
                {
                    snap.Flags &= ~TelemetryFlags.IsFailed;
                    snap.HappinessByte = 128; // 0.5f matching EngineManager.RevivePlayer()
                    _liveSeatTelemetry[keys[i]] = snap;
                }
            }

            var broadcast = new BandCriticalEventPacket
            {
                Kind = BandCriticalEventKind.BandReviveBroadcast,
                SeatId = saviorSeatId,
                SongInputTime = songInputTime,
                ParamInt = _activeRunTotalBandRevives,
            };
            byte[] encoded = OnlinePacketCodec.Encode(OnlinePacketType.BandCriticalEvent, broadcast.Serialize);
            _transport.Broadcast(encoded, NetChannel.CriticalEvent);
            OnCriticalEvent?.Invoke(broadcast);
        }

        private void TryFinalizeSongOutcome(bool forceSynthesizeMissingPeers = false)
        {
            if (!_hostCompletionSubmitted || _outcomeFinalizedForActiveRun || ActiveRunCommand == null)
            {
                return;
            }

            foreach (var peer in _peers.Values)
            {
                if (!peer.CompletionReportReceived && peer.Seats.Count > 0)
                {
                    if (!forceSynthesizeMissingPeers)
                    {
                        return;
                    }

                    SynthesizeMissingPeerCompletion(peer);
                }
            }

            _outcomeFinalizedForActiveRun = true;

            int bandScore = 0;
            int humanCount = 0;
            bool allHumansFc = true;
            int revives = _activeRunTotalBandRevives;
            var seatsList = new List<FinalSeatScoreSummary>(_finalSeatSummaries.Values);

            for (int i = 0; i < seatsList.Count; i++)
            {
                var s = seatsList[i];
                bandScore += s.PersonalScore + s.BandBonusScore;
                humanCount++;
                if (!s.IsFc) allHumansFc = false;
                if (s.StarPowerRevives > 0) revives = Math.Max(revives, s.StarPowerRevives);
            }

            int bandStars = Math.Clamp((int) Math.Floor(ComputeBandStars(bandScore, AuthoritativeBandStarThresholds)), 0, 6);

            var outcome = new SongOutcomePacket
            {
                RunId = ActiveRunCommand.RunId,
                SongHash = ActiveRunCommand.SongHash,
                SongName = _activeRunSongName,
                HumanBandSize = Math.Max(1, humanCount),
                BandScore = bandScore,
                BandStars = bandStars,
                AllHumansFc = humanCount > 0 && allHumansFc,
                BandRevives = revives,
                UnisonPhrasesHit = UnisonTracker.AwardedCount,
                TotalUnisonPhrases = _activeRunTotalUnisonPhrases,
                SetlistSongsCompleted = _activeRunSetlistSongsCompleted,
                HostNewEra = BandSnapshot.CurrentEra,
                AllSeatResults = seatsList,
            };

            Phase = OnlineLobbyPhase.ScoreScreen;
            OnAllPeersSongCompleted?.Invoke(outcome);

            byte[] encoded = OnlinePacketCodec.Encode(OnlinePacketType.SongOutcome, outcome.Serialize);
            _transport.Broadcast(encoded, NetChannel.ControlReliable);
            BroadcastLobbyState();
        }

        private void SynthesizeMissingPeerCompletion(ConnectedPeerState peer)
        {
            for (int i = 0; i < peer.Seats.Count; i++)
            {
                var seat = peer.Seats[i];
                if (_finalSeatSummaries.ContainsKey(seat.SeatId))
                {
                    continue;
                }

                bool hasTelemetry = _liveSeatTelemetry.TryGetValue(seat.SeatId, out var snap);
                int personalScore = hasTelemetry ? snap.PersonalScore : 0;
                int bandBonusScore = hasTelemetry ? snap.PersonalBandBonusScore : 0;
                int notesHit = hasTelemetry ? snap.NotesHit : 0;
                int totalNotes = hasTelemetry ? Math.Max((int) snap.NotesHit, (int) snap.NotesTotalSeen) : 0;
                float percent = totalNotes > 0 ? Math.Clamp((float) notesHit / totalNotes, 0f, 1f) : 0f;

                int[]? seatThresholds = null;
                for (int k = 0; k < peer.LoadStarInfos.Count; k++)
                {
                    if (peer.LoadStarInfos[k].SeatId == seat.SeatId)
                    {
                        seatThresholds = peer.LoadStarInfos[k].StarThresholds;
                        break;
                    }
                }

                int seatStars = seatThresholds != null
                    ? Math.Clamp((int) Math.Floor(ComputeBandStars(personalScore, seatThresholds)), 0, 6)
                    : 0;

                _finalSeatSummaries[seat.SeatId] = new FinalSeatScoreSummary
                {
                    SeatId = seat.SeatId,
                    OwnerPeerId = peer.PeerId.Value,
                    DisplayName = seat.DisplayName,
                    EquippedBadgeId = seat.EquippedBadgeId,
                    GameMode = seat.GameMode,
                    Instrument = seat.Instrument,
                    Difficulty = seat.Difficulty,
                    PersonalScore = personalScore,
                    BandBonusScore = bandBonusScore,
                    Stars = seatStars,
                    Percent = percent,
                    NotesHit = notesHit,
                    TotalNotes = totalNotes,
                    MaxCombo = hasTelemetry ? snap.Combo : 0,
                    IsFc = hasTelemetry && (snap.Flags & TelemetryFlags.IsFcAlive) != 0 && notesHit > 0,
                    IsScoreValid = hasTelemetry && (snap.Flags & TelemetryFlags.ScoreValid) != 0,
                    StarPowerRevives = 0,
                };
            }

            peer.CompletionReportReceived = true;
            BroadcastNotice($"Timed out waiting for {peer.DisplayName}'s final score; settled from live telemetry.", isWarning: true);
        }

        private void BroadcastPauseState(PauseStatePacket pkt)
        {
            byte[] encoded = OnlinePacketCodec.Encode(OnlinePacketType.PauseState, pkt.Serialize);
            _transport.Broadcast(encoded, NetChannel.CriticalEvent);
            OnPauseStateChanged?.Invoke(pkt);
        }

        private void BroadcastSongState()
        {
            if (CurrentSongState.HasSong)
            {
                var ownership = LibraryIntersection.EvaluateHostSong(CurrentSongState.SongHash);
                CurrentSongState.PeerOwnershipMask = ownership.PeerOwnershipMask;
                CurrentSongState.AlternateChartMask = ownership.AlternateChartMask;
            }

            byte[] encoded = OnlinePacketCodec.Encode(OnlinePacketType.LobbySongState, CurrentSongState.Serialize);
            _transport.Broadcast(encoded, NetChannel.ControlReliable);
        }

        private void BroadcastSharedLibrarySummary()
        {
            var chunks = LibraryIntersection.BuildSummaryChunksForHost(NetPeerId.Host.Value);
            var encodedChunks = new List<byte[]>(chunks.Count);
            for (int i = 0; i < chunks.Count; i++)
            {
                var chunk = chunks[i];
                encodedChunks.Add(OnlinePacketCodec.Encode(OnlinePacketType.SharedLibrarySummary, chunk.Serialize));
            }

            foreach (var peer in _peers.Values)
            {
                // Replace any older superseded summary broadcast still draining for this peer
                peer.OutboundBulkQueue.Clear();
                for (int i = 0; i < encodedChunks.Count; i++)
                {
                    peer.OutboundBulkQueue.Enqueue(encodedChunks[i]);
                }
            }

            DrainOutboundBulkQueues();

            if (CurrentSongState.HasSong)
            {
                BroadcastSongState();
            }

            OnLibraryIntersectionUpdated?.Invoke(LibraryIntersection.Revision);
        }

        private void DrainOutboundBulkQueues()
        {
            foreach (var peer in _peers.Values)
            {
                int sent = 0;
                while (peer.OutboundBulkQueue.Count > 0 && sent < MAX_BULK_CHUNKS_PER_PEER_PER_TICK)
                {
                    if (_transport.GetPendingReliableCount(peer.PeerId, NetChannel.BulkReliable) >= MAX_INFLIGHT_BULK_PACKETS_PER_PEER)
                    {
                        break;
                    }

                    byte[] packet = peer.OutboundBulkQueue.Dequeue();
                    _transport.Send(peer.PeerId, packet, NetChannel.BulkReliable);
                    sent++;
                }
            }
        }

        private void BroadcastLobbyState(string hostNotice = "")
        {
            var basePkt = BuildLobbyStatePacket(NetPeerId.Host.Value, hostNotice);
            OnLobbyStateChanged?.Invoke(basePkt);

            foreach (var peer in _peers.Values)
            {
                var perPeer = BuildLobbyStatePacket(peer.PeerId.Value, hostNotice);
                byte[] encoded = OnlinePacketCodec.Encode(OnlinePacketType.LobbyState, perPeer.Serialize);
                _transport.Send(peer.PeerId, encoded, NetChannel.ControlReliable);
            }
        }

        private LobbyStatePacket BuildLobbyStatePacket(int assignedPeerId, string hostNotice)
        {
            var pkt = new LobbyStatePacket
            {
                SessionId = SessionId,
                AssignedPeerId = assignedPeerId,
                HostPeerId = NetPeerId.Host.Value,
                Phase = Phase,
                AllowClientPause = AllowClientPause,
                WagerMode = WagerMode,
                HostNotice = hostNotice ?? string.Empty,
            };

            pkt.Peers.Add(new NetPeerSummary
            {
                PeerId = NetPeerId.Host.Value,
                DisplayName = HostDisplayName,
                EquippedBadgeId = HostEquippedBadgeId,
                RttMs = 0,
                LoadPhase = HostLoadPhase,
                IsHost = true,
                LibrarySongCount = HostLibrarySongCount,
                WagerOptIn = true,
                LibrarySyncPercent = 100,
                Activity = _hostActivity,
                IsReady = _hostIsReady,
                PeerBitIndex = 0,
                LiveAudioBroadcast = _hostLiveAudioBroadcast,
            });

            foreach (var p in _peers.Values)
            {
                pkt.Peers.Add(new NetPeerSummary
                {
                    PeerId = p.PeerId.Value,
                    DisplayName = p.DisplayName,
                    EquippedBadgeId = p.EquippedBadgeId,
                    RttMs = _transport.GetRttMs(p.PeerId),
                    LoadPhase = p.LoadPhase,
                    IsHost = false,
                    LibrarySongCount = p.LibrarySongCount,
                    WagerOptIn = p.WagerOptIn,
                    LibrarySyncPercent = p.LibrarySyncPercent,
                    Activity = p.Activity,
                    IsReady = p.IsReady,
                    PeerBitIndex = (byte) Math.Clamp(p.PeerBitIndex, 0, 7),
                    LiveAudioBroadcast = p.LiveAudioBroadcast,
                });
            }

            for (int i = 0; i < _hostSeats.Count; i++) pkt.Seats.Add(_hostSeats[i].Clone());
            foreach (var p in _peers.Values)
            {
                for (int i = 0; i < p.Seats.Count; i++) pkt.Seats.Add(p.Seats[i].Clone());
            }

            return pkt;
        }

        private byte AllocateSeatId()
        {
            byte id = _nextSeatId++;
            if (_nextSeatId == 0) _nextSeatId = 1;
            return id;
        }

        private int AllocatePeerBitIndex()
        {
            byte used = 1; // bit 0 is Host
            foreach (var p in _peers.Values) used |= (byte) (1 << p.PeerBitIndex);
            for (int bit = 1; bit < 8; bit++)
            {
                if ((used & (1 << bit)) == 0) return bit;
            }

            return 7;
        }

        private static float ComputeBandStars(int score, int[] thresholds)
        {
            if (thresholds == null || thresholds.Length == 0) return 0f;
            int idx = 0;
            while (idx < thresholds.Length && score > thresholds[idx]) idx++;
            if (idx >= thresholds.Length) return thresholds.Length;
            int prev = idx > 0 ? thresholds[idx - 1] : 0;
            int next = thresholds[idx];
            float frac = next > prev ? Math.Clamp((score - prev) / (float) (next - prev), 0f, 1f) : 0f;
            return idx + frac;
        }

        // ---- INetworkTransportListener ----

        public void OnPeerConnected(NetPeerId peer, string remoteEndpoint)
        {
            int bit = AllocatePeerBitIndex();
            var state = new ConnectedPeerState(peer, bit) { RemoteEndPoint = remoteEndpoint };
            _peers[peer] = state;

            // Immediately replicate Band Snapshot & Lobby State
            byte[] snapBytes = OnlinePacketCodec.Encode(OnlinePacketType.NetworkBandSnapshot, BandSnapshot.Serialize);
            _transport.Send(peer, snapBytes, NetChannel.ControlReliable);
            if (CurrentSongState.HasSong)
            {
                byte[] songBytes = OnlinePacketCodec.Encode(OnlinePacketType.LobbySongState, CurrentSongState.Serialize);
                _transport.Send(peer, songBytes, NetChannel.ControlReliable);
            }

            if (!string.IsNullOrEmpty(_activeDynamicTourId) && !string.IsNullOrEmpty(_activeDynamicTourJson))
            {
                var tourChunks = BuildDynamicTourChunkPackets(_activeDynamicTourId, _activeDynamicTourJson);
                for (int i = 0; i < tourChunks.Count; i++)
                {
                    state.OutboundBulkQueue.Enqueue(tourChunks[i]);
                }
                DrainOutboundBulkQueues();
            }

            BroadcastLobbyState();
            OnPeerJoined?.Invoke(peer, remoteEndpoint);
        }

        public void OnPeerDisconnected(NetPeerId peer, NetDisconnectReason reason, string detail)
        {
            if (!_peers.TryGetValue(peer, out var state))
            {
                return;
            }

            _peers.Remove(peer);
            LibraryIntersection.RemovePeer(peer.Value);

            // Clean up all seats owned by dropped peer so remaining band continues without failing!
            for (int i = 0; i < state.Seats.Count; i++)
            {
                byte seatId = state.Seats[i].SeatId;
                _liveSeatTelemetry.Remove(seatId);
                UnisonTracker.RemoveSeat(seatId);
            }

            BroadcastSharedLibrarySummary();
            BroadcastNotice($"{state.DisplayName} disconnected ({reason}).", isWarning: true);
            BroadcastLobbyState();
            OnPeerLeft?.Invoke(peer, reason, detail);

            if (Phase == OnlineLobbyPhase.LoadingSong)
            {
                TryReleaseStartBarrier();
            }
            else if (Phase == OnlineLobbyPhase.InGameplay)
            {
                RecomputeBandAggregatesAndBroadcast();
                TryFinalizeSongOutcome();
            }
        }

        public void OnPacketReceived(NetPeerId peer, ReadOnlySpan<byte> payload, NetChannel channel)
        {
            if (!_peers.TryGetValue(peer, out var state))
            {
                return;
            }

            if (!OnlinePacketCodec.TryReadHeader(payload, out _, out var type, out var reader))
            {
                return;
            }

            switch (type)
            {
                case OnlinePacketType.ClockPing:
                {
                    var ping = ClockPingPacket.Deserialize(ref reader);
                    long now = _transport.MonotonicTimeMs;
                    var pong = new ClockPongPacket(ping.Sequence, ping.ClientSendMonoMs, now, now);
                    byte[] encoded = OnlinePacketCodec.Encode(OnlinePacketType.ClockPong, pong.Serialize);
                    _transport.Send(peer, encoded, NetChannel.UnreliableFast);
                    break;
                }

                case OnlinePacketType.PlayerHello:
                {
                    var hello = PlayerHelloPacket.Deserialize(ref reader);
                    state.ClientInstanceId = hello.ClientInstanceId;
                    state.DisplayName = string.IsNullOrWhiteSpace(hello.DisplayName) ? "Guest" : hello.DisplayName.Trim();
                    state.EquippedBadgeId = hello.EquippedBadgeId ?? string.Empty;
                    state.LibrarySongCount = hello.LibrarySongCount;
                    AssignPeerSeats(state, hello.LocalSeats);
                    BroadcastLobbyState($"{state.DisplayName} joined the band!");
                    break;
                }

                case OnlinePacketType.SeatUpdate:
                {
                    var update = SeatUpdatePacket.Deserialize(ref reader);
                    AssignPeerSeats(state, update.LocalSeats);
                    BroadcastLobbyState();
                    break;
                }

                case OnlinePacketType.LibraryManifestChunk:
                {
                    var chunk = LibraryManifestChunkPacket.Deserialize(ref reader);
                    LibraryIntersection.BeginOrAppendPeerChunk(peer.Value, state.PeerBitIndex, chunk);
                    byte pct = (byte) Math.Clamp(((chunk.ChunkIndex + 1) * 100) / Math.Max(1, (int) chunk.TotalChunks), 0, 100);
                    state.LibrarySyncPercent = pct;
                    bool finished = chunk.ChunkIndex + 1 >= chunk.TotalChunks;
                    if (finished)
                    {
                        state.LibrarySyncPercent = 100;
                        state.LastBroadcastSyncPercent = 100;
                        BroadcastSharedLibrarySummary();
                        BroadcastLobbyState();
                    }
                    else if (pct - state.LastBroadcastSyncPercent >= 20)
                    {
                        state.LastBroadcastSyncPercent = pct;
                        BroadcastLobbyState();
                    }

                    break;
                }

                case OnlinePacketType.PeerActivityUpdate:
                {
                    var act = PeerActivityPacket.Deserialize(ref reader);
                    state.Activity = act.Activity;
                    state.IsReady = act.IsReady;
                    state.LiveAudioBroadcast = act.LiveAudioBroadcast;
                    for (int i = 0; i < state.Seats.Count; i++)
                    {
                        state.Seats[i].IsReady = act.IsReady;
                    }
                    BroadcastLobbyState();
                    break;
                }

                case OnlinePacketType.SongSuggestion:
                {
                    var sug = SongSuggestionPacket.Deserialize(ref reader);
                    sug.SenderPeerId = peer.Value;
                    if (string.IsNullOrWhiteSpace(sug.SenderName)) sug.SenderName = state.DisplayName;
                    OnSongSuggested?.Invoke(sug);
                    var own = LibraryIntersection.EvaluateHostSong(sug.SongHash);
                    BroadcastNotice($"{sug.SenderName} suggests: {sug.SongTitle} — {sug.SongArtist} {own.FormatShortBadge()}", isWarning: false);
                    break;
                }

                case OnlinePacketType.WagerOptIn:
                {
                    var opt = WagerOptInPacket.Deserialize(ref reader);
                    state.WagerOptIn = opt.OptInMatchBuyIn;
                    for (int i = 0; i < state.Seats.Count; i++) state.Seats[i].OptedIntoWager = opt.OptInMatchBuyIn;
                    BroadcastLobbyState();
                    break;
                }

                case OnlinePacketType.PeerLoadState:
                {
                    var load = PeerLoadStatePacket.Deserialize(ref reader);
                    if (ActiveRunCommand == null || load.RunId != ActiveRunCommand.RunId)
                    {
                        break;
                    }

                    state.LoadPhase = load.LoadPhase;
                    if (load.SeatStarInfos.Count > 0)
                    {
                        state.LoadStarInfos.Clear();
                        state.LoadStarInfos.AddRange(load.SeatStarInfos);
                    }

                    if (load.LoadPhase == OnlinePeerLoadPhase.MissingSongError)
                    {
                        HostAbortToMenu($"{state.DisplayName} failed to load song: {load.DetailMessage}");
                        break;
                    }

                    BroadcastLobbyState();
                    TryReleaseStartBarrier();
                    break;
                }

                case OnlinePacketType.PlayerTelemetry:
                {
                    if (Phase != OnlineLobbyPhase.InGameplay) break;
                    var tel = PlayerTelemetryPacket.Deserialize(ref reader);
                    for (int i = 0; i < tel.Seats.Count; i++)
                    {
                        var snap = tel.Seats[i];
                        if (OwnsSeat(state, snap.SeatId))
                        {
                            _liveSeatTelemetry[snap.SeatId] = snap;
                        }
                    }

                    break;
                }

                case OnlinePacketType.InputFrameBatch:
                {
                    if (Phase != OnlineLobbyPhase.InGameplay) break;
                    var batch = InputFrameBatchPacket.Deserialize(ref reader);
                    if (!OwnsSeat(state, batch.SeatId)) break;

                    // Zero-copy relay to all other connected peers + notify Host's local gameplay renderer
                    _transport.Broadcast(payload, NetChannel.UnreliableFast, exclude: peer);
                    OnRemoteInputBatchReceived?.Invoke(batch);
                    break;
                }

                case OnlinePacketType.LiveAudioFrame:
                {
                    if (Phase != OnlineLobbyPhase.InGameplay) break;
                    var frame = LiveAudioFramePacket.Deserialize(ref reader);
                    if (!OwnsSeat(state, frame.SeatId)) break;

                    // Zero-copy relay to all other connected peers + deliver to Host's local live mixer
                    _transport.Broadcast(payload, NetChannel.UnreliableFast, exclude: peer);
                    OnRemoteLiveAudioFrameReceived?.Invoke(frame);
                    break;
                }

                case OnlinePacketType.BandCriticalEvent:
                {
                    if (Phase != OnlineLobbyPhase.InGameplay) break;
                    var evt = BandCriticalEventPacket.Deserialize(ref reader);
                    ProcessCriticalEvent(peer, evt);
                    break;
                }

                case OnlinePacketType.PauseState:
                {
                    var req = PauseStatePacket.Deserialize(ref reader);
                    if (req.Action == PauseActionKind.ClientPauseRequest && Phase == OnlineLobbyPhase.InGameplay)
                    {
                        long now = _transport.MonotonicTimeMs;
                        if (!AllowClientPause)
                        {
                            SendNoticeToPeer(peer, "Host has disabled guest band pauses.", isWarning: true);
                        }
                        else if (now - state.LastClientPauseRequestMs < CLIENT_PAUSE_COOLDOWN_MS)
                        {
                            int remSec = (int) Math.Ceiling((CLIENT_PAUSE_COOLDOWN_MS - (now - state.LastClientPauseRequestMs)) / 1000.0);
                            SendNoticeToPeer(peer, $"Band pause on cooldown ({remSec}s left).", isWarning: true);
                        }
                        else
                        {
                            state.LastClientPauseRequestMs = now;
                            var pause = new PauseStatePacket
                            {
                                Action = PauseActionKind.Pause,
                                InitiatorPeerId = peer.Value,
                                InitiatorName = state.DisplayName,
                                PauseSongTime = req.PauseSongTime,
                            };
                            BroadcastPauseState(pause);
                            BroadcastNotice($"{state.DisplayName} paused the band.", isWarning: false);
                        }
                    }

                    break;
                }

                case OnlinePacketType.SongCompletionReport:
                {
                    var report = SongCompletionReportPacket.Deserialize(ref reader);
                    if (ActiveRunCommand == null || report.RunId != ActiveRunCommand.RunId || _outcomeFinalizedForActiveRun) break;
                    for (int i = 0; i < report.LocalSeatResults.Count; i++)
                    {
                        var s = report.LocalSeatResults[i];
                        if (OwnsSeat(state, s.SeatId))
                        {
                            _finalSeatSummaries[s.SeatId] = s;
                        }
                    }

                    state.CompletionReportReceived = true;
                    TryFinalizeSongOutcome();
                    break;
                }
            }
        }

        public void OnLanBeaconDiscovered(LanBeaconInfo beacon)
        {
            // Host does not consume client LAN discovery beacons
        }

        private void AssignPeerSeats(ConnectedPeerState state, List<NetSeatDescriptor> incoming)
        {
            var oldIds = new List<byte>();
            for (int i = 0; i < state.Seats.Count; i++) oldIds.Add(state.Seats[i].SeatId);

            state.Seats.Clear();
            int existingOtherSeats = _hostSeats.Count;
            foreach (var p in _peers.Values)
            {
                if (p.PeerId != state.PeerId) existingOtherSeats += p.Seats.Count;
            }

            int existingOtherVocals = CountHostVocalSeats() + CountRemoteVocalSeats(excludePeer: state.PeerId);
            int acceptedPeerVocals = 0;
            bool rejectedExcessVocal = false;

            int allowed = Math.Max(0, OnlineProtocolConstants.MAX_TOTAL_SEATS - existingOtherSeats);
            for (int i = 0; i < incoming.Count && state.Seats.Count < allowed; i++)
            {
                var seat = incoming[i].Clone();
                if (IsVocalSeat(seat))
                {
                    if (existingOtherVocals + acceptedPeerVocals >= OnlineProtocolConstants.MAX_SIMULTANEOUS_VOCALISTS)
                    {
                        rejectedExcessVocal = true;
                        continue;
                    }
                    acceptedPeerVocals++;
                }

                seat.OwnerPeerId = state.PeerId.Value;
                seat.OptedIntoWager = state.WagerOptIn;
                int assignedIndex = state.Seats.Count;
                seat.SeatId = (assignedIndex < oldIds.Count && oldIds[assignedIndex] != 0) ? oldIds[assignedIndex] : AllocateSeatId();
                state.Seats.Add(seat);
            }

            if (rejectedExcessVocal)
            {
                SendNoticeToPeer(state.PeerId, OnlineProtocolConstants.MAX_VOCALISTS_NOTICE, isWarning: true);
                OnNotice?.Invoke(OnlineProtocolConstants.MAX_VOCALISTS_NOTICE, true);
            }
        }

        private static bool OwnsSeat(ConnectedPeerState state, byte seatId)
        {
            for (int i = 0; i < state.Seats.Count; i++)
            {
                if (state.Seats[i].SeatId == seatId) return true;
            }

            return false;
        }
    }
}
