using System;

namespace YARG.Core.Networking.Transport
{
    public enum NetChannel : byte
    {
        /// <summary>ReliableOrdered lane 0: Handshake, Lobby, BandSnapshot, Setlist, Outcomes.</summary>
        ControlReliable = 0,

        /// <summary>Unreliable Sequenced lane 1: 20 Hz gameplay telemetry (drops stale older packets).</summary>
        StateSequenced = 1,

        /// <summary>ReliableOrdered lane 2: Low-head-of-line critical events (SP toggle, Unison, Fail, Revive, Start, Pause).</summary>
        CriticalEvent = 2,

        /// <summary>Unreliable lane 3: NTP clock Ping/Pong, Phase B rolling-window GameInputs, Phase C 5 ms audio.</summary>
        UnreliableFast = 3,

        /// <summary>ReliableOrdered lane 4: Paced bulk transfers (LibraryManifestChunk, SharedLibrarySummary) isolated from ControlReliable.</summary>
        BulkReliable = 4,
    }

    public enum NetDisconnectReason : byte
    {
        Unknown = 0,
        NormalQuit = 1,
        Timeout = 2,
        ConnectionFailed = 3,
        RejectedPinOrVersion = 4,
        LobbyFull = 5,
        KickedByHost = 6,
        HostClosedLobby = 7,
    }

    public readonly struct NetPeerId : IEquatable<NetPeerId>, IComparable<NetPeerId>
    {
        public static readonly NetPeerId None = new(0);
        public static readonly NetPeerId Host = new(1);

        public readonly int Value;
        public bool IsValid => Value > 0;

        public NetPeerId(int value)
        {
            Value = value;
        }

        public bool Equals(NetPeerId other) => Value == other.Value;
        public override bool Equals(object? obj) => obj is NetPeerId other && Equals(other);
        public override int GetHashCode() => Value;
        public int CompareTo(NetPeerId other) => Value.CompareTo(other.Value);
        public override string ToString() => Value > 0 ? $"Peer#{Value}" : "Peer#None";

        public static bool operator ==(NetPeerId a, NetPeerId b) => a.Value == b.Value;
        public static bool operator !=(NetPeerId a, NetPeerId b) => a.Value != b.Value;
    }

    public readonly struct LanBeaconInfo
    {
        public readonly string EndPointAddress;
        public readonly int HostPort;
        public readonly string BandName;
        public readonly string HostName;
        public readonly byte CurrentPeers;
        public readonly byte MaxPeers;
        public readonly byte EraNumber;
        public readonly bool RequiresPin;

        public LanBeaconInfo(
            string endPointAddress,
            int hostPort,
            string bandName,
            string hostName,
            byte currentPeers,
            byte maxPeers,
            byte eraNumber,
            bool requiresPin)
        {
            EndPointAddress = endPointAddress;
            HostPort = hostPort;
            BandName = bandName;
            HostName = hostName;
            CurrentPeers = currentPeers;
            MaxPeers = maxPeers;
            EraNumber = eraNumber;
            RequiresPin = requiresPin;
        }
    }

    public interface INetworkTransportListener
    {
        void OnPeerConnected(NetPeerId peer, string remoteEndpoint);
        void OnPeerDisconnected(NetPeerId peer, NetDisconnectReason reason, string detail);
        void OnPacketReceived(NetPeerId peer, ReadOnlySpan<byte> payload, NetChannel channel);
        void OnLanBeaconDiscovered(LanBeaconInfo beacon);
    }

    public interface INetworkTransport : IDisposable
    {
        bool IsRunning { get; }
        bool IsHost { get; }
        int LocalPort { get; }
        long MonotonicTimeMs { get; }

        void SetListener(INetworkTransportListener? listener);
        bool StartHost(int port, int maxPeers, string connectionTicket);
        bool StartClient(string hostOrIp, int port, string connectionTicket);
        void Stop();
        void PollEvents();
        void Send(NetPeerId peer, ReadOnlySpan<byte> payload, NetChannel channel);
        void Broadcast(ReadOnlySpan<byte> payload, NetChannel channel, NetPeerId exclude = default);
        void DisconnectPeer(NetPeerId peer, NetDisconnectReason reason, string detail = "");
        int GetRttMs(NetPeerId peer);
        int GetPendingReliableCount(NetPeerId peer, NetChannel channel);
        void SendLanBeacon(ReadOnlySpan<byte> payload, int beaconPort);
    }
}
