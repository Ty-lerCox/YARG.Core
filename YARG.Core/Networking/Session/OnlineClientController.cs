using System;
using System.Collections.Generic;
using YARG.Core.Networking.Discovery;
using YARG.Core.Networking.Protocol;
using YARG.Core.Networking.Sync;
using YARG.Core.Networking.Transport;
using YARG.Core.Song;

namespace YARG.Core.Networking.Session
{
    public sealed class OnlineClientController : INetworkTransportListener, IDisposable
    {
        private const long CLOCK_PING_LOBBY_INTERVAL_MS = 1000;
        private const long CLOCK_PING_GAMEPLAY_INTERVAL_MS = 2000;
        private const int MAX_BULK_CHUNKS_PER_TICK = 6;
        private const int MAX_INFLIGHT_BULK_PACKETS = 24;

        private readonly INetworkTransport _transport;
        private readonly Dictionary<byte, SeatTelemetrySnapshot> _latestTelemetryBySeat = new();
        private readonly List<NetSeatDescriptor> _localSeatDrafts = new();
        private readonly Queue<byte[]> _outboundBulkChunks = new();
        private int _totalBulkLibraryChunks;
        private string _incomingDynamicTourId = string.Empty;
        private readonly Dictionary<ushort, byte[]> _incomingDynamicTourChunks = new();
        private ushort _incomingDynamicTourTotalChunks;

        private long _lastClockPingMs = -10000;
        private ushort _telemetrySeq;
        private int _localLibraryRevision;
        private IReadOnlyList<LibraryManifestEntry> _localLibraryEntries = Array.Empty<LibraryManifestEntry>();
        private bool _helloSent;

        public OnlineClientController(INetworkTransport transport)
        {
            _transport = transport ?? throw new ArgumentNullException(nameof(transport));
            _transport.SetListener(this);
        }

        public Guid ClientInstanceId { get; } = Guid.NewGuid();
        public string DisplayName { get; private set; } = "Player";
        public string EquippedBadgeId { get; private set; } = string.Empty;
        public bool IsConnected { get; private set; }
        public bool IsConnecting => _transport.IsRunning && !IsConnected;
        public int AssignedPeerId { get; private set; }
        public long MonotonicTimeMs => _transport.MonotonicTimeMs;
        public int HostRttMs => IsConnected ? _transport.GetRttMs(NetPeerId.Host) : 0;
        public int PendingBulkChunksToSend => _outboundBulkChunks.Count;
        public int LibraryUploadPercent => _totalBulkLibraryChunks <= 0
            ? 100
            : Math.Clamp(((_totalBulkLibraryChunks - _outboundBulkChunks.Count) * 100) / _totalBulkLibraryChunks, 0, 100);
        public OnlinePeerActivity LocalActivity { get; private set; } = OnlinePeerActivity.InLobby;
        public bool LocalReady { get; private set; } = true;
        public LiveAudioBroadcastFlags LocalLiveAudioBroadcast { get; private set; } = LiveAudioBroadcastFlags.None;
        public string ActiveDynamicTourId { get; private set; } = string.Empty;
        public string ActiveDynamicTourJson { get; private set; } = string.Empty;

        public LobbyStatePacket? LatestLobbyState { get; private set; }
        /// <summary>
        /// In-memory replicated Host Band snapshot (NEVER persisted to Client's local accounts.db).
        /// </summary>
        public NetworkBandSnapshotPacket? HostBandSnapshot { get; private set; }
        public LobbySongStatePacket? CurrentSongState { get; private set; }
        public LoadSongCommandPacket? ActiveRunCommand { get; private set; }
        public SongStartPacket? ActiveSongStart { get; private set; }
        public PlayerTelemetryPacket? LatestBandTelemetry { get; private set; }

        public bool OptedIntoGuestWager { get; private set; }
        public long ActiveEscrowedWagerBuyIn { get; private set; }

        public ClockSyncService ClockSync { get; } = new();
        public LibraryIntersectionEngine LibraryIntersection { get; } = new();
        public IReadOnlyDictionary<byte, SeatTelemetrySnapshot> LiveSeatTelemetry => _latestTelemetryBySeat;

        public event Action? OnConnectedToHost;
        public event Action<NetDisconnectReason, string, bool>? OnDisconnectedFromHost; // (reason, detail, shouldRefundGuestWager)
        public event Action<LobbyStatePacket>? OnLobbyStateReceived;
        public event Action<NetworkBandSnapshotPacket>? OnBandSnapshotReceived;
        public event Action<LobbySongStatePacket>? OnSongStateReceived;
        public event Action<int>? OnSharedLibraryUpdated;
        public event Action<LoadSongCommandPacket>? OnLoadSongCommandReceived;
        public event Action<SongStartPacket, long>? OnSongStartScheduled; // (packet, localScheduledStartMonoMs)
        public event Action<PlayerTelemetryPacket>? OnBandTelemetryReceived;
        public event Action<InputFrameBatchPacket>? OnRemoteInputBatchReceived;
        public event Action<LiveAudioFramePacket>? OnRemoteLiveAudioFrameReceived;
        public event Action<BandCriticalEventPacket>? OnCriticalEventReceived;
        public event Action<PauseStatePacket>? OnPauseStateReceived;
        public event Action<SongOutcomePacket>? OnSongOutcomeReceived;
        public event Action<TourGigResultPacket>? OnTourGigResultReceived;
        public event Action<string, bool>? OnNoticeReceived;
        public event Action<LanBeaconInfo>? OnLanBeaconDiscoveredEvent;
        public event Action<string, string>? OnDynamicTourSnapshotReceived;

        public bool Connect(
            string hostOrIp,
            int port,
            string pin,
            string displayName,
            string equippedBadgeId,
            IReadOnlyList<NetSeatDescriptor> localSeats,
            IReadOnlyList<LibraryManifestEntry> localLibrary,
            int libraryRevision = 1)
        {
            Disconnect();
            DisplayName = string.IsNullOrWhiteSpace(displayName) ? "Player" : displayName.Trim();
            EquippedBadgeId = equippedBadgeId ?? string.Empty;
            _localSeatDrafts.Clear();
            if (localSeats != null)
            {
                for (int i = 0; i < localSeats.Count; i++) _localSeatDrafts.Add(localSeats[i].Clone());
            }

            _localLibraryEntries = localLibrary ?? Array.Empty<LibraryManifestEntry>();
            _localLibraryRevision = libraryRevision;
            _helloSent = false;
            ClockSync.Reset();
            LibraryIntersection.Clear();

            string ticket = OnlineProtocolConstants.CONNECTION_PREFIX + NetworkEndpointDetector.NormalizePin(pin);
            return _transport.StartClient(hostOrIp, port, ticket);
        }

        public void Disconnect()
        {
            bool wasConnected = IsConnected;
            _transport.Stop();
            IsConnected = false;
            AssignedPeerId = 0;
            _helloSent = false;
            LatestLobbyState = null;
            HostBandSnapshot = null;
            CurrentSongState = null;
            ActiveRunCommand = null;
            ActiveSongStart = null;
            _latestTelemetryBySeat.Clear();
            _outboundBulkChunks.Clear();
            _totalBulkLibraryChunks = 0;
            _incomingDynamicTourId = string.Empty;
            _incomingDynamicTourChunks.Clear();
            _incomingDynamicTourTotalChunks = 0;
            ActiveDynamicTourId = string.Empty;
            ActiveDynamicTourJson = string.Empty;
            OptedIntoGuestWager = false;
            ActiveEscrowedWagerBuyIn = 0;
            if (wasConnected)
            {
                OnDisconnectedFromHost?.Invoke(NetDisconnectReason.NormalQuit, "Disconnected locally.", false);
            }
        }

        public void Dispose() => Disconnect();

        public void Tick()
        {
            if (!_transport.IsRunning)
            {
                return;
            }

            _transport.PollEvents();

            if (!IsConnected)
            {
                return;
            }

            DrainOutboundBulkQueue();

            long now = _transport.MonotonicTimeMs;
            long interval = LatestLobbyState?.Phase == OnlineLobbyPhase.InGameplay
                ? CLOCK_PING_GAMEPLAY_INTERVAL_MS
                : CLOCK_PING_LOBBY_INTERVAL_MS;

            if (now - _lastClockPingMs >= interval)
            {
                _lastClockPingMs = now;
                var ping = ClockSync.CreatePing(now);
                byte[] encoded = OnlinePacketCodec.Encode(OnlinePacketType.ClockPing, ping.Serialize);
                _transport.Send(NetPeerId.Host, encoded, NetChannel.UnreliableFast);
            }
        }

        public void SendSeatUpdate(IReadOnlyList<NetSeatDescriptor> localSeats)
        {
            _localSeatDrafts.Clear();
            for (int i = 0; i < localSeats.Count; i++) _localSeatDrafts.Add(localSeats[i].Clone());

            if (!IsConnected) return;
            var pkt = new SeatUpdatePacket();
            for (int i = 0; i < _localSeatDrafts.Count; i++) pkt.LocalSeats.Add(_localSeatDrafts[i].Clone());
            byte[] encoded = OnlinePacketCodec.Encode(OnlinePacketType.SeatUpdate, pkt.Serialize);
            _transport.Send(NetPeerId.Host, encoded, NetChannel.ControlReliable);
        }

        public void SendUpdatedLibrary(IReadOnlyList<LibraryManifestEntry> entries, int libraryRevision)
        {
            _localLibraryEntries = entries ?? Array.Empty<LibraryManifestEntry>();
            _localLibraryRevision = libraryRevision;
            if (IsConnected)
            {
                UploadLibraryManifestChunks();
            }
        }

        public void SetGuestWagerOptIn(bool optIn, long escrowedBuyIn)
        {
            OptedIntoGuestWager = optIn;
            ActiveEscrowedWagerBuyIn = optIn ? Math.Max(0, escrowedBuyIn) : 0;
            if (!IsConnected) return;
            var pkt = new WagerOptInPacket { OptInMatchBuyIn = optIn, EscrowedBuyIn = ActiveEscrowedWagerBuyIn };
            byte[] encoded = OnlinePacketCodec.Encode(OnlinePacketType.WagerOptIn, pkt.Serialize);
            _transport.Send(NetPeerId.Host, encoded, NetChannel.ControlReliable);
        }

        public void ReportLoadState(
            OnlinePeerLoadPhase loadPhase,
            IReadOnlyList<SeatLoadStarInfo>? seatStars = null,
            string detailMessage = "")
        {
            if (!IsConnected || ActiveRunCommand == null) return;
            var pkt = new PeerLoadStatePacket
            {
                RunId = ActiveRunCommand.RunId,
                LoadPhase = loadPhase,
                DetailMessage = detailMessage ?? string.Empty,
            };
            if (seatStars != null)
            {
                for (int i = 0; i < seatStars.Count; i++) pkt.SeatStarInfos.Add(seatStars[i]);
            }

            byte[] encoded = OnlinePacketCodec.Encode(OnlinePacketType.PeerLoadState, pkt.Serialize);
            _transport.Send(NetPeerId.Host, encoded, NetChannel.ControlReliable);
        }

        public void SendLocalTelemetry(IReadOnlyList<SeatTelemetrySnapshot> localSnapshots)
        {
            if (!IsConnected) return;
            var pkt = new PlayerTelemetryPacket { Sequence = ++_telemetrySeq };
            for (int i = 0; i < localSnapshots.Count; i++)
            {
                pkt.Seats.Add(localSnapshots[i]);
                _latestTelemetryBySeat[localSnapshots[i].SeatId] = localSnapshots[i];
            }

            byte[] encoded = OnlinePacketCodec.Encode(OnlinePacketType.PlayerTelemetry, pkt.Serialize);
            _transport.Send(NetPeerId.Host, encoded, NetChannel.StateSequenced);
        }

        public void SendCriticalEvent(BandCriticalEventPacket evt)
        {
            if (!IsConnected) return;
            byte[] encoded = OnlinePacketCodec.Encode(OnlinePacketType.BandCriticalEvent, evt.Serialize);
            _transport.Send(NetPeerId.Host, encoded, NetChannel.CriticalEvent);
        }

        public void SendLocalInputBatch(InputFrameBatchPacket batch)
        {
            if (!IsConnected || batch == null) return;
            byte[] encoded = OnlinePacketCodec.Encode(OnlinePacketType.InputFrameBatch, batch.Serialize);
            _transport.Send(NetPeerId.Host, encoded, NetChannel.UnreliableFast);
        }

        public void SendLocalLiveAudioFrame(LiveAudioFramePacket frame)
        {
            if (!IsConnected || frame == null || frame.PayloadBytes.Length == 0) return;
            byte[] encoded = OnlinePacketCodec.Encode(OnlinePacketType.LiveAudioFrame, frame.Serialize);
            _transport.Send(NetPeerId.Host, encoded, NetChannel.UnreliableFast);
        }

        public void RequestBandPause(double currentSongTime)
        {
            if (!IsConnected) return;
            var pkt = new PauseStatePacket
            {
                Action = PauseActionKind.ClientPauseRequest,
                InitiatorPeerId = AssignedPeerId,
                InitiatorName = DisplayName,
                PauseSongTime = currentSongTime,
            };
            byte[] encoded = OnlinePacketCodec.Encode(OnlinePacketType.PauseState, pkt.Serialize);
            _transport.Send(NetPeerId.Host, encoded, NetChannel.CriticalEvent);
        }

        public void SendSongCompletionReport(IReadOnlyList<FinalSeatScoreSummary> localSeatResults)
        {
            if (!IsConnected || ActiveRunCommand == null) return;
            var pkt = new SongCompletionReportPacket { RunId = ActiveRunCommand.RunId };
            for (int i = 0; i < localSeatResults.Count; i++) pkt.LocalSeatResults.Add(localSeatResults[i]);
            byte[] encoded = OnlinePacketCodec.Encode(OnlinePacketType.SongCompletionReport, pkt.Serialize);
            _transport.Send(NetPeerId.Host, encoded, NetChannel.ControlReliable);
        }

        public void SendPeerActivity(OnlinePeerActivity activity, bool isReady, LiveAudioBroadcastFlags? liveAudioBroadcast = null)
        {
            LocalActivity = activity;
            LocalReady = isReady;
            if (liveAudioBroadcast.HasValue) LocalLiveAudioBroadcast = liveAudioBroadcast.Value;
            if (!IsConnected) return;
            var pkt = new PeerActivityPacket
            {
                Activity = activity,
                IsReady = isReady,
                LiveAudioBroadcast = LocalLiveAudioBroadcast,
            };
            byte[] encoded = OnlinePacketCodec.Encode(OnlinePacketType.PeerActivityUpdate, pkt.Serialize);
            _transport.Send(NetPeerId.Host, encoded, NetChannel.ControlReliable);
        }

        public void SendSongSuggestion(HashWrapper songHash, string title, string artist)
        {
            if (!IsConnected) return;
            var pkt = new SongSuggestionPacket
            {
                SenderPeerId = AssignedPeerId,
                SenderName = DisplayName,
                SongHash = songHash,
                SongTitle = title ?? string.Empty,
                SongArtist = artist ?? string.Empty,
            };
            byte[] encoded = OnlinePacketCodec.Encode(OnlinePacketType.SongSuggestion, pkt.Serialize);
            _transport.Send(NetPeerId.Host, encoded, NetChannel.ControlReliable);
        }

        public List<NetSeatDescriptor> GetAssignedLocalSeats()
        {
            var result = new List<NetSeatDescriptor>();
            if (LatestLobbyState == null || AssignedPeerId == 0) return result;
            for (int i = 0; i < LatestLobbyState.Seats.Count; i++)
            {
                if (LatestLobbyState.Seats[i].OwnerPeerId == AssignedPeerId)
                {
                    result.Add(LatestLobbyState.Seats[i].Clone());
                }
            }

            return result;
        }

        public List<NetSeatDescriptor> GetRemoteSeats()
        {
            var result = new List<NetSeatDescriptor>();
            if (LatestLobbyState == null) return result;
            for (int i = 0; i < LatestLobbyState.Seats.Count; i++)
            {
                if (LatestLobbyState.Seats[i].OwnerPeerId != AssignedPeerId)
                {
                    result.Add(LatestLobbyState.Seats[i].Clone());
                }
            }

            return result;
        }

        public SongOwnershipStatus EvaluateSongOwnership(HashWrapper songHash) =>
            LibraryIntersection.EvaluateClientSong(songHash);

        private void UploadLibraryManifestChunks()
        {
            _outboundBulkChunks.Clear();
            var chunks = LibraryIntersectionEngine.BuildManifestChunks(_localLibraryRevision, _localLibraryEntries);
            _totalBulkLibraryChunks = chunks.Count;
            for (int i = 0; i < chunks.Count; i++)
            {
                var chunk = chunks[i];
                byte[] encoded = OnlinePacketCodec.Encode(OnlinePacketType.LibraryManifestChunk, chunk.Serialize);
                _outboundBulkChunks.Enqueue(encoded);
            }

            DrainOutboundBulkQueue();
        }

        private void DrainOutboundBulkQueue()
        {
            if (!IsConnected || _outboundBulkChunks.Count == 0)
            {
                return;
            }

            int sent = 0;
            while (_outboundBulkChunks.Count > 0 && sent < MAX_BULK_CHUNKS_PER_TICK)
            {
                if (_transport.GetPendingReliableCount(NetPeerId.Host, NetChannel.BulkReliable) >= MAX_INFLIGHT_BULK_PACKETS)
                {
                    break;
                }

                byte[] packet = _outboundBulkChunks.Dequeue();
                _transport.Send(NetPeerId.Host, packet, NetChannel.BulkReliable);
                sent++;
            }
        }

        // ---- INetworkTransportListener ----

        public void OnPeerConnected(NetPeerId peer, string remoteEndpoint)
        {
            IsConnected = true;
            _lastClockPingMs = -10000;

            if (!_helloSent)
            {
                _helloSent = true;
                var hello = new PlayerHelloPacket
                {
                    ClientInstanceId = ClientInstanceId,
                    DisplayName = DisplayName,
                    EquippedBadgeId = EquippedBadgeId,
                    LibrarySongCount = _localLibraryEntries.Count,
                };
                for (int i = 0; i < _localSeatDrafts.Count; i++) hello.LocalSeats.Add(_localSeatDrafts[i].Clone());

                byte[] helloBytes = OnlinePacketCodec.Encode(OnlinePacketType.PlayerHello, hello.Serialize);
                _transport.Send(NetPeerId.Host, helloBytes, NetChannel.ControlReliable);

                // Kick off immediate NTP clock sync burst + library manifest upload
                var ping = ClockSync.CreatePing(_transport.MonotonicTimeMs);
                byte[] pingBytes = OnlinePacketCodec.Encode(OnlinePacketType.ClockPing, ping.Serialize);
                _transport.Send(NetPeerId.Host, pingBytes, NetChannel.UnreliableFast);

                UploadLibraryManifestChunks();
            }

            OnConnectedToHost?.Invoke();
        }

        public void OnPeerDisconnected(NetPeerId peer, NetDisconnectReason reason, string detail)
        {
            bool shouldRefundGuestWager = OptedIntoGuestWager && ActiveEscrowedWagerBuyIn > 0 &&
                reason is NetDisconnectReason.Timeout or NetDisconnectReason.HostClosedLobby or NetDisconnectReason.ConnectionFailed;

            IsConnected = false;
            AssignedPeerId = 0;
            _helloSent = false;
            ActiveRunCommand = null;
            ActiveSongStart = null;
            _outboundBulkChunks.Clear();
            OptedIntoGuestWager = false;
            ActiveEscrowedWagerBuyIn = 0;
            OnDisconnectedFromHost?.Invoke(reason, detail, shouldRefundGuestWager);
        }

        public void OnPacketReceived(NetPeerId peer, ReadOnlySpan<byte> payload, NetChannel channel)
        {
            if (!OnlinePacketCodec.TryReadHeader(payload, out _, out var type, out var reader))
            {
                return;
            }

            switch (type)
            {
                case OnlinePacketType.ClockPong:
                {
                    var pong = ClockPongPacket.Deserialize(ref reader);
                    ClockSync.OnPongReceived(pong, _transport.MonotonicTimeMs);
                    break;
                }

                case OnlinePacketType.LobbyState:
                {
                    var lobby = LobbyStatePacket.Deserialize(ref reader);
                    LatestLobbyState = lobby;
                    if (lobby.AssignedPeerId > 0)
                    {
                        AssignedPeerId = lobby.AssignedPeerId;
                    }

                    OnLobbyStateReceived?.Invoke(lobby);
                    break;
                }

                case OnlinePacketType.NetworkBandSnapshot:
                {
                    var snap = NetworkBandSnapshotPacket.Deserialize(ref reader);
                    HostBandSnapshot = snap;
                    OnBandSnapshotReceived?.Invoke(snap);
                    break;
                }

                case OnlinePacketType.SharedLibrarySummary:
                {
                    var chunk = SharedLibrarySummaryPacket.Deserialize(ref reader);
                    LibraryIntersection.ApplyClientSummaryChunk(chunk);
                    if (chunk.ChunkIndex + 1 >= chunk.TotalChunks)
                    {
                        OnSharedLibraryUpdated?.Invoke(LibraryIntersection.Revision);
                    }

                    break;
                }

                case OnlinePacketType.LobbySongState:
                {
                    var songState = LobbySongStatePacket.Deserialize(ref reader);
                    CurrentSongState = songState;
                    OnSongStateReceived?.Invoke(songState);
                    break;
                }

                case OnlinePacketType.LoadSongCommand:
                {
                    var cmd = LoadSongCommandPacket.Deserialize(ref reader);
                    ActiveRunCommand = cmd;
                    ActiveSongStart = null;
                    _latestTelemetryBySeat.Clear();
                    OnLoadSongCommandReceived?.Invoke(cmd);
                    break;
                }

                case OnlinePacketType.SongStart:
                {
                    var start = SongStartPacket.Deserialize(ref reader);
                    if (ActiveRunCommand == null || start.RunId != ActiveRunCommand.RunId) break;
                    ActiveSongStart = start;
                    short myOffset = start.GetOffsetForPeer(AssignedPeerId);
                    long hostTargetMs = start.BaseStartServerMonoMs + myOffset;
                    long localTargetMs = ClockSync.HasSync
                        ? ClockSync.HostTimeToLocalMonoMs(hostTargetMs)
                        : _transport.MonotonicTimeMs + 150;
                    OnSongStartScheduled?.Invoke(start, localTargetMs);
                    break;
                }

                case OnlinePacketType.PlayerTelemetry:
                {
                    var tel = PlayerTelemetryPacket.Deserialize(ref reader);
                    LatestBandTelemetry = tel;
                    for (int i = 0; i < tel.Seats.Count; i++)
                    {
                        _latestTelemetryBySeat[tel.Seats[i].SeatId] = tel.Seats[i];
                    }

                    OnBandTelemetryReceived?.Invoke(tel);
                    break;
                }

                case OnlinePacketType.InputFrameBatch:
                {
                    var batch = InputFrameBatchPacket.Deserialize(ref reader);
                    OnRemoteInputBatchReceived?.Invoke(batch);
                    break;
                }

                case OnlinePacketType.LiveAudioFrame:
                {
                    var frame = LiveAudioFramePacket.Deserialize(ref reader);
                    OnRemoteLiveAudioFrameReceived?.Invoke(frame);
                    break;
                }

                case OnlinePacketType.BandCriticalEvent:
                {
                    var evt = BandCriticalEventPacket.Deserialize(ref reader);
                    OnCriticalEventReceived?.Invoke(evt);
                    break;
                }

                case OnlinePacketType.PauseState:
                {
                    var pause = PauseStatePacket.Deserialize(ref reader);
                    OnPauseStateReceived?.Invoke(pause);
                    break;
                }

                case OnlinePacketType.SongOutcome:
                {
                    var outcome = SongOutcomePacket.Deserialize(ref reader);
                    OnSongOutcomeReceived?.Invoke(outcome);
                    break;
                }

                case OnlinePacketType.TourGigResult:
                {
                    var gig = TourGigResultPacket.Deserialize(ref reader);
                    OptedIntoGuestWager = false;
                    ActiveEscrowedWagerBuyIn = 0;
                    OnTourGigResultReceived?.Invoke(gig);
                    break;
                }

                case OnlinePacketType.NoticeToast:
                {
                    var toast = NoticeToastPacket.Deserialize(ref reader);
                    OnNoticeReceived?.Invoke(toast.Message, toast.IsWarning);
                    break;
                }

                case OnlinePacketType.DynamicTourSnapshotChunk:
                {
                    var chunk = DynamicTourSnapshotChunkPacket.Deserialize(ref reader);
                    if (!string.Equals(_incomingDynamicTourId, chunk.TourId, StringComparison.Ordinal) ||
                        _incomingDynamicTourTotalChunks != chunk.TotalChunks)
                    {
                        _incomingDynamicTourId = chunk.TourId;
                        _incomingDynamicTourTotalChunks = chunk.TotalChunks;
                        _incomingDynamicTourChunks.Clear();
                    }

                    _incomingDynamicTourChunks[chunk.ChunkIndex] = chunk.PayloadBytes;
                    if (_incomingDynamicTourTotalChunks > 0 &&
                        _incomingDynamicTourChunks.Count >= _incomingDynamicTourTotalChunks)
                    {
                        int totalBytes = 0;
                        for (ushort i = 0; i < _incomingDynamicTourTotalChunks; i++)
                        {
                            if (_incomingDynamicTourChunks.TryGetValue(i, out var part)) totalBytes += part.Length;
                        }

                        byte[] assembled = new byte[totalBytes];
                        int pos = 0;
                        for (ushort i = 0; i < _incomingDynamicTourTotalChunks; i++)
                        {
                            if (_incomingDynamicTourChunks.TryGetValue(i, out var part) && part.Length > 0)
                            {
                                Buffer.BlockCopy(part, 0, assembled, pos, part.Length);
                                pos += part.Length;
                            }
                        }

                        ActiveDynamicTourId = chunk.TourId;
                        ActiveDynamicTourJson = System.Text.Encoding.UTF8.GetString(assembled);
                        _incomingDynamicTourChunks.Clear();
                        OnDynamicTourSnapshotReceived?.Invoke(ActiveDynamicTourId, ActiveDynamicTourJson);
                    }

                    break;
                }
            }
        }

        public void OnLanBeaconDiscovered(LanBeaconInfo beacon)
        {
            OnLanBeaconDiscoveredEvent?.Invoke(beacon);
        }
    }
}
