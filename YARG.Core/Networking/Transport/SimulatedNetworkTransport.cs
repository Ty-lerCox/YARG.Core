using System;
using System.Collections.Generic;

namespace YARG.Core.Networking.Transport
{
    public sealed class SimulatedLinkCondition
    {
        public double OneWayLatencyMs;
        public double JitterMs;
        public double PacketLossRate;
        public int MaxDatagramBytes = 1280; // Tailscale WireGuard MTU ceiling
        public bool EnforceMtuOnUnreliable = true;
    }

    /// <summary>
    /// Deterministic in-memory packet router for headless multi-peer simulation
    /// with programmable latency, jitter, packet loss, MTU assertions, and disconnect injection.
    /// </summary>
    public sealed class SimulatedNetworkHub
    {
        private sealed class QueuedPacket
        {
            public SimulatedNetworkTransport Target = null!;
            public NetPeerId SenderPeerId;
            public byte[] Payload = Array.Empty<byte>();
            public NetChannel Channel;
            public long DeliverAtMs;
            public ulong Seq;
        }

        private readonly List<SimulatedNetworkTransport> _nodes = new();
        private readonly List<QueuedPacket> _inFlight = new();
        private readonly Dictionary<(SimulatedNetworkTransport, SimulatedNetworkTransport), SimulatedLinkCondition> _links = new();
        private readonly Random _rng;

        private long _clockMs;
        private ulong _nextSeq = 1;

        public SimulatedNetworkHub(int seed = 1337)
        {
            _rng = new Random(seed);
        }

        public long CurrentTimeMs => _clockMs;
        public SimulatedLinkCondition DefaultCondition { get; } = new();
        public int DroppedPacketsCount { get; private set; }
        public int MtuViolationCount { get; private set; }

        public SimulatedNetworkTransport CreateNode(string name, int initialClockOffsetMs = 0)
        {
            var node = new SimulatedNetworkTransport(this, name, initialClockOffsetMs);
            _nodes.Add(node);
            return node;
        }

        public void SetLinkCondition(SimulatedNetworkTransport a, SimulatedNetworkTransport b, SimulatedLinkCondition condition)
        {
            _links[(a, b)] = condition;
            _links[(b, a)] = condition;
        }

        public SimulatedLinkCondition GetCondition(SimulatedNetworkTransport from, SimulatedNetworkTransport to)
        {
            return _links.TryGetValue((from, to), out var cond) ? cond : DefaultCondition;
        }

        internal SimulatedNetworkTransport? FindHostOnPort(int port)
        {
            for (int i = 0; i < _nodes.Count; i++)
            {
                if (_nodes[i].IsRunning && _nodes[i].IsHost && _nodes[i].LocalPort == port)
                {
                    return _nodes[i];
                }
            }

            return null;
        }

        internal void EnqueuePacket(
            SimulatedNetworkTransport from,
            SimulatedNetworkTransport to,
            NetPeerId senderPeerIdOnTarget,
            ReadOnlySpan<byte> payload,
            NetChannel channel)
        {
            var cond = GetCondition(from, to);
            bool isReliable = channel is NetChannel.ControlReliable or NetChannel.CriticalEvent or NetChannel.BulkReliable;

            if (!isReliable && cond.EnforceMtuOnUnreliable && payload.Length > cond.MaxDatagramBytes)
            {
                MtuViolationCount++;
                throw new InvalidOperationException(
                    $"Unreliable datagram {payload.Length}B exceeded Tailscale MTU {cond.MaxDatagramBytes}B on {channel}.");
            }

            if (cond.PacketLossRate > 0.0 && _rng.NextDouble() < cond.PacketLossRate)
            {
                DroppedPacketsCount++;
                if (!isReliable)
                {
                    return;
                }

                // Simulate reliable retransmit penalty (~2x one-way latency + 15ms)
                double retransmitDelay = Math.Max(20.0, cond.OneWayLatencyMs * 2.2 + 15.0);
                double jitterR = (cond.JitterMs > 0.0) ? ((_rng.NextDouble() * 2.0 - 1.0) * cond.JitterMs) : 0.0;
                long deliverR = _clockMs + Math.Max(1L, (long) Math.Round(cond.OneWayLatencyMs + retransmitDelay + jitterR));
                _inFlight.Add(new QueuedPacket
                {
                    Target = to,
                    SenderPeerId = senderPeerIdOnTarget,
                    Payload = payload.ToArray(),
                    Channel = channel,
                    DeliverAtMs = deliverR,
                    Seq = _nextSeq++,
                });
                return;
            }

            double jitter = (cond.JitterMs > 0.0) ? ((_rng.NextDouble() * 2.0 - 1.0) * cond.JitterMs) : 0.0;
            double delay = Math.Max(0.0, cond.OneWayLatencyMs + jitter);
            long deliverAt = _clockMs + Math.Max(1L, (long) Math.Round(delay));

            // Preserve FIFO ordering for ReliableOrdered channels per (from, to, channel)
            if (isReliable)
            {
                for (int i = 0; i < _inFlight.Count; i++)
                {
                    var existing = _inFlight[i];
                    if (existing.Target == to && existing.SenderPeerId == senderPeerIdOnTarget && existing.Channel == channel)
                    {
                        if (existing.DeliverAtMs > deliverAt)
                        {
                            deliverAt = existing.DeliverAtMs;
                        }
                    }
                }
            }

            _inFlight.Add(new QueuedPacket
            {
                Target = to,
                SenderPeerId = senderPeerIdOnTarget,
                Payload = payload.ToArray(),
                Channel = channel,
                DeliverAtMs = deliverAt,
                Seq = _nextSeq++,
            });
        }

        internal int CountInFlightPackets(SimulatedNetworkTransport to, NetPeerId senderPeerIdOnTarget, NetChannel channel)
        {
            int count = 0;
            for (int i = 0; i < _inFlight.Count; i++)
            {
                var p = _inFlight[i];
                if (p.Target == to && p.SenderPeerId == senderPeerIdOnTarget && p.Channel == channel)
                {
                    count++;
                }
            }

            return count;
        }

        public void Advance(long deltaMs)
        {
            if (deltaMs < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(deltaMs));
            }

            _clockMs += deltaMs;
            DeliverDuePackets();
        }

        public void DeliverDuePackets()
        {
            // Stable order by DeliverAtMs then Seq
            _inFlight.Sort((a, b) =>
            {
                int cmp = a.DeliverAtMs.CompareTo(b.DeliverAtMs);
                return cmp != 0 ? cmp : a.Seq.CompareTo(b.Seq);
            });

            int i = 0;
            while (i < _inFlight.Count)
            {
                var pkt = _inFlight[i];
                if (pkt.DeliverAtMs > _clockMs)
                {
                    break;
                }

                _inFlight.RemoveAt(i);
                pkt.Target.ReceiveSimulated(pkt.SenderPeerId, pkt.Payload, pkt.Channel, pkt.Seq);
            }
        }
    }

    public sealed class SimulatedNetworkTransport : INetworkTransport
    {
        private sealed class SimPeer
        {
            public NetPeerId PeerId;
            public SimulatedNetworkTransport Remote = null!;
            public NetPeerId LocalIdOnRemote;
            public ulong HighestSequencedSeq;
        }

        private readonly SimulatedNetworkHub _hub;
        private readonly string _name;
        private readonly int _clockOffsetMs;
        private readonly Dictionary<NetPeerId, SimPeer> _peers = new();
        private readonly Queue<Action> _pendingEvents = new();

        private INetworkTransportListener? _listener;
        private int _maxPeers = 4;
        private int _nextPeerId = 2;
        private string _connectionTicket = string.Empty;

        public SimulatedNetworkTransport(SimulatedNetworkHub hub, string name, int clockOffsetMs = 0)
        {
            _hub = hub;
            _name = name;
            _clockOffsetMs = clockOffsetMs;
        }

        public string Name => _name;
        public bool IsRunning { get; private set; }
        public bool IsHost { get; private set; }
        public int LocalPort { get; private set; }
        public long MonotonicTimeMs => _hub.CurrentTimeMs + _clockOffsetMs;

        public void SetListener(INetworkTransportListener? listener) => _listener = listener;

        public bool StartHost(int port, int maxPeers, string connectionTicket)
        {
            Stop();
            IsRunning = true;
            IsHost = true;
            LocalPort = port;
            _maxPeers = Math.Max(1, maxPeers);
            _connectionTicket = connectionTicket ?? string.Empty;
            _nextPeerId = 2;
            return true;
        }

        public bool StartClient(string hostOrIp, int port, string connectionTicket)
        {
            Stop();
            IsRunning = true;
            IsHost = false;
            LocalPort = 0;
            _connectionTicket = connectionTicket ?? string.Empty;

            var host = _hub.FindHostOnPort(port);
            if (host == null)
            {
                _pendingEvents.Enqueue(() =>
                    _listener?.OnPeerDisconnected(NetPeerId.Host, NetDisconnectReason.ConnectionFailed, "No host listening on simulated port."));
                return true;
            }

            if (!string.Equals(host._connectionTicket, _connectionTicket, StringComparison.Ordinal))
            {
                _pendingEvents.Enqueue(() =>
                    _listener?.OnPeerDisconnected(NetPeerId.Host, NetDisconnectReason.RejectedPinOrVersion, "Invalid session PIN or protocol version."));
                return true;
            }

            if (host._peers.Count >= host._maxPeers)
            {
                _pendingEvents.Enqueue(() =>
                    _listener?.OnPeerDisconnected(NetPeerId.Host, NetDisconnectReason.LobbyFull, "Lobby is full."));
                return true;
            }

            var assignedClientPeerId = new NetPeerId(host._nextPeerId++);
            host._peers[assignedClientPeerId] = new SimPeer
            {
                PeerId = assignedClientPeerId,
                Remote = this,
                LocalIdOnRemote = NetPeerId.Host,
            };

            _peers[NetPeerId.Host] = new SimPeer
            {
                PeerId = NetPeerId.Host,
                Remote = host,
                LocalIdOnRemote = assignedClientPeerId,
            };

            host._pendingEvents.Enqueue(() => host._listener?.OnPeerConnected(assignedClientPeerId, $"sim://{_name}"));
            _pendingEvents.Enqueue(() => _listener?.OnPeerConnected(NetPeerId.Host, $"sim://{host._name}:{port}"));
            return true;
        }

        public void Stop()
        {
            if (!IsRunning)
            {
                return;
            }

            var copy = new List<SimPeer>(_peers.Values);
            _peers.Clear();
            IsRunning = false;
            var reason = IsHost ? NetDisconnectReason.HostClosedLobby : NetDisconnectReason.NormalQuit;
            foreach (var p in copy)
            {
                p.Remote.NotifyRemoteDisconnected(p.LocalIdOnRemote, reason, $"{_name} closed connection.");
            }
        }

        public void ForceSimulateDrop(NetDisconnectReason reason = NetDisconnectReason.Timeout)
        {
            var copy = new List<SimPeer>(_peers.Values);
            _peers.Clear();
            IsRunning = false;
            foreach (var p in copy)
            {
                p.Remote.NotifyRemoteDisconnected(p.LocalIdOnRemote, reason, $"{_name} dropped abruptly.");
            }
        }

        private void NotifyRemoteDisconnected(NetPeerId peerId, NetDisconnectReason reason, string detail)
        {
            if (_peers.Remove(peerId))
            {
                _pendingEvents.Enqueue(() => _listener?.OnPeerDisconnected(peerId, reason, detail));
            }
        }

        internal void ReceiveSimulated(NetPeerId senderPeerId, byte[] payload, NetChannel channel, ulong seq)
        {
            if (!IsRunning || !_peers.TryGetValue(senderPeerId, out var peer))
            {
                return;
            }

            if (channel == NetChannel.StateSequenced)
            {
                if (seq < peer.HighestSequencedSeq)
                {
                    return; // Sequenced channel drops older out-of-order packets
                }

                peer.HighestSequencedSeq = seq;
            }

            _pendingEvents.Enqueue(() => _listener?.OnPacketReceived(senderPeerId, payload, channel));
        }

        public void PollEvents()
        {
            while (_pendingEvents.Count > 0)
            {
                var action = _pendingEvents.Dequeue();
                action();
            }
        }

        public void Send(NetPeerId peer, ReadOnlySpan<byte> payload, NetChannel channel)
        {
            if (!IsRunning || !_peers.TryGetValue(peer, out var target))
            {
                return;
            }

            _hub.EnqueuePacket(this, target.Remote, target.LocalIdOnRemote, payload, channel);
        }

        public void Broadcast(ReadOnlySpan<byte> payload, NetChannel channel, NetPeerId exclude = default)
        {
            if (!IsRunning)
            {
                return;
            }

            foreach (var kvp in _peers)
            {
                if (exclude.IsValid && kvp.Key == exclude)
                {
                    continue;
                }

                _hub.EnqueuePacket(this, kvp.Value.Remote, kvp.Value.LocalIdOnRemote, payload, channel);
            }
        }

        public void DisconnectPeer(NetPeerId peer, NetDisconnectReason reason, string detail = "")
        {
            if (_peers.TryGetValue(peer, out var target))
            {
                _peers.Remove(peer);
                target.Remote.NotifyRemoteDisconnected(target.LocalIdOnRemote, reason, detail);
                _pendingEvents.Enqueue(() => _listener?.OnPeerDisconnected(peer, reason, detail));
            }
        }

        public int GetRttMs(NetPeerId peer)
        {
            if (!_peers.TryGetValue(peer, out var target))
            {
                return 0;
            }

            var cond = _hub.GetCondition(this, target.Remote);
            return (int) Math.Round(cond.OneWayLatencyMs * 2.0);
        }

        public int GetPendingReliableCount(NetPeerId peer, NetChannel channel)
        {
            if (!_peers.TryGetValue(peer, out var target))
            {
                return 0;
            }

            return _hub.CountInFlightPackets(target.Remote, target.LocalIdOnRemote, channel);
        }

        public void SendLanBeacon(ReadOnlySpan<byte> payload, int beaconPort)
        {
            // No-op in simulated mode unless explicitly tested over real LiteNetTransport
        }

        public void Dispose() => Stop();
    }
}
