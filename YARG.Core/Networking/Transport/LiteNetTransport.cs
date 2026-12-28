using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using LiteNetLib;
using LiteNetLib.Utils;
using YARG.Core.Logging;
using YARG.Core.Networking.Protocol;

namespace YARG.Core.Networking.Transport
{
    /// <summary>
    /// Unified pure-C# UDP transport backed by LiteNetLib 2.1.6.
    /// Tailscale (100.64.0.0/10, MagicDNS), LAN IP, and Direct Port-Forwarded WAN IP
    /// share the exact same socket codepath with automatic MTU discovery &amp; fragmentation.
    /// </summary>
    public sealed class LiteNetTransport : INetworkTransport, INetEventListener
    {
        private sealed class YargNetLogger : INetLogger
        {
            public void WriteNet(NetLogLevel level, string str, params object[] args)
            {
                string msg = args != null && args.Length > 0 ? string.Format(str, args) : str;
                if (level == NetLogLevel.Error)
                {
                    YargLogger.LogFormatError("[Online/LiteNetLib] {0}", msg);
                }
                else if (level == NetLogLevel.Warning)
                {
                    YargLogger.LogFormatWarning("[Online/LiteNetLib] {0}", msg);
                }
            }
        }

        private static readonly long _startTimestamp = Stopwatch.GetTimestamp();
        private static readonly double _ticksToMs = 1000.0 / Stopwatch.Frequency;

        private readonly Dictionary<NetPeerId, NetPeer> _idToPeer = new();
        private readonly Dictionary<int, NetPeerId> _liteIdToPeerId = new();

        private NetManager? _netManager;
        private INetworkTransportListener? _listener;
        private int _maxPeers = OnlineProtocolConstants.MAX_CONNECTED_PEERS;
        private string _connectionTicket = string.Empty;
        private int _nextClientPeerId = 2;

        static LiteNetTransport()
        {
            NetDebug.Logger ??= new YargNetLogger();
        }

        public bool IsRunning => _netManager != null && _netManager.IsRunning;
        public bool IsHost { get; private set; }
        public int LocalPort => _netManager?.LocalPort ?? 0;
        public long MonotonicTimeMs => (long) ((Stopwatch.GetTimestamp() - _startTimestamp) * _ticksToMs);

        public void SetListener(INetworkTransportListener? listener) => _listener = listener;

        public bool StartHost(int port, int maxPeers, string connectionTicket)
        {
            Stop();
            IsHost = true;
            _maxPeers = Math.Clamp(maxPeers, 1, 16);
            _connectionTicket = connectionTicket ?? string.Empty;
            _nextClientPeerId = 2;

            var mgr = CreateManager();
            if (!mgr.Start(port))
            {
                YargLogger.LogFormatError("[Online] Failed to bind UDP host socket on port {0}.", port);
                return false;
            }

            _netManager = mgr;
            return true;
        }

        public bool StartClient(string hostOrIp, int port, string connectionTicket)
        {
            Stop();
            IsHost = false;
            _connectionTicket = connectionTicket ?? string.Empty;

            var mgr = CreateManager();
            if (!mgr.Start())
            {
                YargLogger.LogError("[Online] Failed to start UDP client socket.");
                return false;
            }

            _netManager = mgr;
            var peer = mgr.Connect(hostOrIp, port, _connectionTicket);
            if (peer == null)
            {
                YargLogger.LogFormatError("[Online] Unable to resolve or initiate UDP connection to {0}:{1}.", hostOrIp, port);
                Stop();
                return false;
            }

            return true;
        }

        private NetManager CreateManager()
        {
            return new NetManager(this)
            {
                ChannelsCount = 5,
                UpdateTime = 5,
                PingInterval = 1000,
                DisconnectTimeout = 6000,
                ReconnectDelay = 500,
                MaxConnectAttempts = 10,
                UnconnectedMessagesEnabled = true,
                BroadcastReceiveEnabled = true,
                IPv6Enabled = true,
                EnableStatistics = false,
            };
        }

        public void Stop()
        {
            if (_netManager != null)
            {
                try
                {
                    _netManager.Stop(sendDisconnectMessages: true);
                }
                catch
                {
                    // Ignore shutdown races
                }

                _netManager = null;
            }

            _idToPeer.Clear();
            _liteIdToPeerId.Clear();
            IsHost = false;
        }

        public void PollEvents()
        {
            _netManager?.PollEvents();
        }

        public void Send(NetPeerId peer, ReadOnlySpan<byte> payload, NetChannel channel)
        {
            if (!_idToPeer.TryGetValue(peer, out var netPeer))
            {
                return;
            }

            MapChannel(channel, out byte channelNum, out DeliveryMethod method);
            byte[] data = payload.ToArray();
            netPeer.Send(data, 0, data.Length, channelNum, method);
        }

        public void Broadcast(ReadOnlySpan<byte> payload, NetChannel channel, NetPeerId exclude = default)
        {
            if (_idToPeer.Count == 0)
            {
                return;
            }

            MapChannel(channel, out byte channelNum, out DeliveryMethod method);
            byte[] data = payload.ToArray();
            foreach (var kvp in _idToPeer)
            {
                if (exclude.IsValid && kvp.Key == exclude)
                {
                    continue;
                }

                kvp.Value.Send(data, 0, data.Length, channelNum, method);
            }
        }

        public void DisconnectPeer(NetPeerId peer, NetDisconnectReason reason, string detail = "")
        {
            if (_idToPeer.TryGetValue(peer, out var netPeer) && _netManager != null)
            {
                var writer = new NetDataWriter();
                writer.Put((byte) reason);
                writer.Put(detail ?? string.Empty);
                _netManager.DisconnectPeer(netPeer, writer);
            }
        }

        public int GetRttMs(NetPeerId peer)
        {
            return _idToPeer.TryGetValue(peer, out var netPeer) ? netPeer.RoundTripTime : 0;
        }

        public int GetPendingReliableCount(NetPeerId peer, NetChannel channel)
        {
            if (!_idToPeer.TryGetValue(peer, out var netPeer))
            {
                return 0;
            }

            MapChannel(channel, out byte channelNum, out DeliveryMethod method);
            if (method != DeliveryMethod.ReliableOrdered && method != DeliveryMethod.ReliableUnordered)
            {
                return 0;
            }

            return netPeer.GetPacketsCountInReliableQueue(channelNum, method == DeliveryMethod.ReliableOrdered);
        }

        public void SendLanBeacon(ReadOnlySpan<byte> payload, int beaconPort)
        {
            if (_netManager == null || !_netManager.IsRunning)
            {
                return;
            }

            byte[] data = payload.ToArray();
            _netManager.SendBroadcast(data, 0, data.Length, beaconPort);
        }

        public void Dispose() => Stop();

        private static void MapChannel(NetChannel channel, out byte channelNumber, out DeliveryMethod deliveryMethod)
        {
            switch (channel)
            {
                case NetChannel.ControlReliable:
                    channelNumber = 0;
                    deliveryMethod = DeliveryMethod.ReliableOrdered;
                    break;
                case NetChannel.StateSequenced:
                    channelNumber = 1;
                    deliveryMethod = DeliveryMethod.Sequenced;
                    break;
                case NetChannel.CriticalEvent:
                    channelNumber = 2;
                    deliveryMethod = DeliveryMethod.ReliableOrdered;
                    break;
                case NetChannel.BulkReliable:
                    channelNumber = 4;
                    deliveryMethod = DeliveryMethod.ReliableOrdered;
                    break;
                case NetChannel.UnreliableFast:
                default:
                    channelNumber = 3;
                    deliveryMethod = DeliveryMethod.Unreliable;
                    break;
            }
        }

        private static NetChannel UnmapChannel(byte channelNumber, DeliveryMethod deliveryMethod)
        {
            if (deliveryMethod == DeliveryMethod.Unreliable) return NetChannel.UnreliableFast;
            if (deliveryMethod == DeliveryMethod.Sequenced) return NetChannel.StateSequenced;
            if (channelNumber == 4) return NetChannel.BulkReliable;
            return channelNumber == 2 ? NetChannel.CriticalEvent : NetChannel.ControlReliable;
        }

        // ---- INetEventListener ----

        public void OnConnectionRequest(ConnectionRequest request)
        {
            if (!IsHost)
            {
                request.Reject();
                return;
            }

            if (_idToPeer.Count >= _maxPeers)
            {
                var rejectFull = new NetDataWriter();
                rejectFull.Put((byte) NetDisconnectReason.LobbyFull);
                rejectFull.Put("Lobby is full.");
                request.Reject(rejectFull);
                return;
            }

            string ticket = request.Data.AvailableBytes > 0 ? request.Data.GetString() : string.Empty;
            if (!string.Equals(ticket, _connectionTicket, StringComparison.Ordinal))
            {
                var rejectPin = new NetDataWriter();
                rejectPin.Put((byte) NetDisconnectReason.RejectedPinOrVersion);
                rejectPin.Put("Invalid session PIN or incompatible FretShift version.");
                request.Reject(rejectPin);
                return;
            }

            request.Accept();
        }

        public void OnPeerConnected(NetPeer peer)
        {
            var peerId = IsHost ? new NetPeerId(_nextClientPeerId++) : NetPeerId.Host;
            _idToPeer[peerId] = peer;
            _liteIdToPeerId[peer.Id] = peerId;
            _listener?.OnPeerConnected(peerId, peer.Address.ToString());
        }

        public void OnPeerDisconnected(NetPeer peer, DisconnectInfo disconnectInfo)
        {
            NetPeerId peerId;
            if (!_liteIdToPeerId.TryGetValue(peer.Id, out peerId))
            {
                peerId = IsHost ? NetPeerId.None : NetPeerId.Host;
            }
            else
            {
                _liteIdToPeerId.Remove(peer.Id);
                _idToPeer.Remove(peerId);
            }

            var reason = MapDisconnectReason(disconnectInfo.Reason);
            string detail = disconnectInfo.Reason.ToString();

            if (disconnectInfo.AdditionalData != null && disconnectInfo.AdditionalData.AvailableBytes >= 1)
            {
                try
                {
                    reason = (NetDisconnectReason) disconnectInfo.AdditionalData.GetByte();
                    if (disconnectInfo.AdditionalData.AvailableBytes >= 2)
                    {
                        detail = disconnectInfo.AdditionalData.GetString();
                    }
                }
                catch
                {
                    // Fallback to LiteNetLib reason
                }
            }

            _listener?.OnPeerDisconnected(peerId, reason, detail);
        }

        public void OnNetworkReceive(NetPeer peer, NetPacketReader reader, byte channelNumber, DeliveryMethod deliveryMethod)
        {
            try
            {
                if (!_liteIdToPeerId.TryGetValue(peer.Id, out var peerId))
                {
                    return;
                }

                int available = reader.AvailableBytes;
                if (available <= 0)
                {
                    return;
                }

                var slice = new ReadOnlySpan<byte>(reader.RawData, reader.Position, available);
                _listener?.OnPacketReceived(peerId, slice, UnmapChannel(channelNumber, deliveryMethod));
            }
            finally
            {
                reader.Recycle();
            }
        }

        public void OnNetworkReceiveUnconnected(IPEndPoint remoteEndPoint, NetPacketReader reader, UnconnectedMessageType messageType)
        {
            try
            {
                int available = reader.AvailableBytes;
                if (available <= 0)
                {
                    return;
                }

                var slice = new ReadOnlySpan<byte>(reader.RawData, reader.Position, available);
                if (OnlinePacketCodec.TryDecodeLanBeacon(slice, remoteEndPoint.Address.ToString(), out var beacon))
                {
                    _listener?.OnLanBeaconDiscovered(beacon);
                }
            }
            finally
            {
                reader.Recycle();
            }
        }

        public void OnNetworkError(IPEndPoint endPoint, SocketError socketError)
        {
            YargLogger.LogFormatWarning("[Online/LiteNetLib] Socket error from {0}: {1}",
                endPoint?.ToString() ?? "local", socketError);
        }

        public void OnNetworkLatencyUpdate(NetPeer peer, int latency)
        {
            // RTT is read via peer.RoundTripTime
        }

        private static NetDisconnectReason MapDisconnectReason(DisconnectReason reason) => reason switch
        {
            DisconnectReason.Timeout => NetDisconnectReason.Timeout,
            DisconnectReason.ConnectionRejected => NetDisconnectReason.RejectedPinOrVersion,
            DisconnectReason.ConnectionFailed or DisconnectReason.HostUnreachable or DisconnectReason.NetworkUnreachable =>
                NetDisconnectReason.ConnectionFailed,
            DisconnectReason.RemoteConnectionClose => NetDisconnectReason.HostClosedLobby,
            DisconnectReason.DisconnectPeerCalled => NetDisconnectReason.NormalQuit,
            _ => NetDisconnectReason.Unknown,
        };
    }
}
