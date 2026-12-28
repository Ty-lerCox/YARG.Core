using System;
using System.Collections.Generic;
using System.Text;
using YARG.Core.Networking.Protocol;
using YARG.Core.Song;

namespace YARG.Core.Networking.Sync
{
    public readonly struct SongOwnershipStatus
    {
        public readonly int HaveExactCount;
        public readonly int TotalPeerCount;
        public readonly int AlternateChartCount;
        public readonly byte PeerOwnershipMask;
        public readonly byte AlternateChartMask;
        public readonly ushort SharedPlayableModeMask;
        public readonly bool RealGuitarTabConsistent;

        public bool AllPeersHaveSong => TotalPeerCount > 0 && HaveExactCount >= TotalPeerCount;

        public SongOwnershipStatus(
            int haveExactCount,
            int totalPeerCount,
            int alternateChartCount,
            byte peerOwnershipMask,
            byte alternateChartMask,
            ushort sharedPlayableModeMask,
            bool realGuitarTabConsistent)
        {
            HaveExactCount = haveExactCount;
            TotalPeerCount = totalPeerCount;
            AlternateChartCount = alternateChartCount;
            PeerOwnershipMask = peerOwnershipMask;
            AlternateChartMask = alternateChartMask;
            SharedPlayableModeMask = sharedPlayableModeMask;
            RealGuitarTabConsistent = realGuitarTabConsistent;
        }

        public string FormatShortBadge()
        {
            if (TotalPeerCount <= 1)
            {
                return string.Empty;
            }

            if (AllPeersHaveSong)
            {
                return $"[{HaveExactCount}/{TotalPeerCount}]";
            }

            if (AlternateChartCount > 0)
            {
                return $"[{HaveExactCount}/{TotalPeerCount} EXACT • {AlternateChartCount} DIFF CHART]";
            }

            return $"[{HaveExactCount}/{TotalPeerCount} HAVE SONG]";
        }
    }

    /// <summary>
    /// Maintains per-peer song hash ownership, alternate-chart title/artist detection,
    /// Real Guitar dynamic overlay consistency, and Tailscale-MTU-safe chunk serialization.
    /// </summary>
    public sealed class LibraryIntersectionEngine
    {
        private sealed class PeerLibrary
        {
            public readonly int PeerBitIndex; // 0..7
            public readonly Dictionary<HashWrapper, LibraryManifestEntry> ByHash = new();
            public readonly HashSet<uint> TitleArtistHashes = new();

            public PeerLibrary(int peerBitIndex)
            {
                PeerBitIndex = peerBitIndex;
            }
        }

        private readonly Dictionary<int, PeerLibrary> _peers = new();
        private readonly Dictionary<HashWrapper, SharedSongOwnershipEntry> _clientSummaryCache = new();

        public int Revision { get; private set; }
        public byte ConnectedPeersMask { get; private set; }

        public void Clear()
        {
            _peers.Clear();
            _clientSummaryCache.Clear();
            ConnectedPeersMask = 0;
            Revision++;
        }

        public void SetPeerLibrary(int peerId, int peerBitIndex, IReadOnlyList<LibraryManifestEntry> entries)
        {
            int bit = Math.Clamp(peerBitIndex, 0, 7);
            var lib = new PeerLibrary(bit);
            for (int i = 0; i < entries.Count; i++)
            {
                var e = entries[i];
                lib.ByHash[e.Hash] = e;
                if (e.NormalizedTitleArtistHash != 0)
                {
                    lib.TitleArtistHashes.Add(e.NormalizedTitleArtistHash);
                }
            }

            _peers[peerId] = lib;
            RebuildConnectedMask();
            Revision++;
        }

        public void BeginOrAppendPeerChunk(int peerId, int peerBitIndex, LibraryManifestChunkPacket chunk)
        {
            int bit = Math.Clamp(peerBitIndex, 0, 7);
            if (chunk.ChunkIndex == 0 || !_peers.TryGetValue(peerId, out var lib))
            {
                lib = new PeerLibrary(bit);
                _peers[peerId] = lib;
            }

            for (int i = 0; i < chunk.Entries.Count; i++)
            {
                var e = chunk.Entries[i];
                lib.ByHash[e.Hash] = e;
                if (e.NormalizedTitleArtistHash != 0)
                {
                    lib.TitleArtistHashes.Add(e.NormalizedTitleArtistHash);
                }
            }

            if (chunk.ChunkIndex + 1 >= chunk.TotalChunks)
            {
                RebuildConnectedMask();
                Revision++;
            }
        }

        public void RemovePeer(int peerId)
        {
            if (_peers.Remove(peerId))
            {
                RebuildConnectedMask();
                Revision++;
            }
        }

        private void RebuildConnectedMask()
        {
            byte mask = 0;
            foreach (var lib in _peers.Values)
            {
                mask |= (byte) (1 << lib.PeerBitIndex);
            }

            ConnectedPeersMask = mask;
        }

        public SongOwnershipStatus EvaluateHostSong(HashWrapper songHash)
        {
            int totalPeers = _peers.Count;
            if (totalPeers == 0)
            {
                return new SongOwnershipStatus(0, 0, 0, 0, 0, 0, true);
            }

            // Locate reference entry for title-artist hash & RG tab hash comparison
            uint refTitleHash = 0;
            uint refRgTabHash = 0;
            foreach (var lib in _peers.Values)
            {
                if (lib.ByHash.TryGetValue(songHash, out var found))
                {
                    refTitleHash = found.NormalizedTitleArtistHash;
                    if (found.RealGuitarTabHash != 0)
                    {
                        refRgTabHash = found.RealGuitarTabHash;
                    }

                    break;
                }
            }

            byte exactMask = 0;
            byte altMask = 0;
            int exactCount = 0;
            int altCount = 0;
            ushort sharedModes = ushort.MaxValue;
            bool rgConsistent = true;

            foreach (var lib in _peers.Values)
            {
                byte bit = (byte) (1 << lib.PeerBitIndex);
                if (lib.ByHash.TryGetValue(songHash, out var entry))
                {
                    exactMask |= bit;
                    exactCount++;
                    sharedModes &= entry.PlayableModeMask;
                    if (refRgTabHash != 0 && entry.RealGuitarTabHash != 0 && entry.RealGuitarTabHash != refRgTabHash)
                    {
                        rgConsistent = false;
                    }
                }
                else if (refTitleHash != 0 && lib.TitleArtistHashes.Contains(refTitleHash))
                {
                    altMask |= bit;
                    altCount++;
                }
            }

            if (exactCount == 0)
            {
                sharedModes = 0;
            }

            return new SongOwnershipStatus(
                exactCount,
                totalPeers,
                altCount,
                exactMask,
                altMask,
                sharedModes,
                rgConsistent);
        }

        public List<SharedLibrarySummaryPacket> BuildSummaryChunksForHost(int hostPeerId)
        {
            var chunks = new List<SharedLibrarySummaryPacket>();
            if (!_peers.TryGetValue(hostPeerId, out var hostLib) || hostLib.ByHash.Count == 0)
            {
                chunks.Add(new SharedLibrarySummaryPacket
                {
                    SummaryRevision = Revision,
                    ConnectedPeersMask = ConnectedPeersMask,
                    ChunkIndex = 0,
                    TotalChunks = 1,
                });
                return chunks;
            }

            var all = new List<SharedSongOwnershipEntry>(hostLib.ByHash.Count);
            foreach (var hash in hostLib.ByHash.Keys)
            {
                var status = EvaluateHostSong(hash);
                all.Add(new SharedSongOwnershipEntry(
                    hash,
                    status.PeerOwnershipMask,
                    status.AlternateChartMask,
                    status.SharedPlayableModeMask,
                    status.RealGuitarTabConsistent));
            }

            int chunkSize = OnlineProtocolConstants.MAX_LIBRARY_CHUNK_ENTRIES;
            int totalChunks = Math.Max(1, (all.Count + chunkSize - 1) / chunkSize);
            for (int c = 0; c < totalChunks; c++)
            {
                var pkt = new SharedLibrarySummaryPacket
                {
                    SummaryRevision = Revision,
                    ConnectedPeersMask = ConnectedPeersMask,
                    ChunkIndex = (ushort) c,
                    TotalChunks = (ushort) totalChunks,
                };
                int start = c * chunkSize;
                int end = Math.Min(all.Count, start + chunkSize);
                for (int i = start; i < end; i++) pkt.Entries.Add(all[i]);
                chunks.Add(pkt);
            }

            return chunks;
        }

        public void ApplyClientSummaryChunk(SharedLibrarySummaryPacket chunk)
        {
            if (chunk.ChunkIndex == 0)
            {
                _clientSummaryCache.Clear();
            }

            ConnectedPeersMask = chunk.ConnectedPeersMask;
            for (int i = 0; i < chunk.Entries.Count; i++)
            {
                var e = chunk.Entries[i];
                _clientSummaryCache[e.Hash] = e;
            }

            if (chunk.ChunkIndex + 1 >= chunk.TotalChunks)
            {
                Revision = chunk.SummaryRevision;
            }
        }

        public SongOwnershipStatus EvaluateClientSong(HashWrapper songHash)
        {
            int totalPeers = CountBits(ConnectedPeersMask);
            if (_clientSummaryCache.TryGetValue(songHash, out var entry))
            {
                return new SongOwnershipStatus(
                    CountBits(entry.PeerOwnershipMask),
                    totalPeers,
                    CountBits(entry.AlternateChartMask),
                    entry.PeerOwnershipMask,
                    entry.AlternateChartMask,
                    entry.SharedPlayableModeMask,
                    entry.RealGuitarTabConsistent);
            }

            return new SongOwnershipStatus(0, totalPeers, 0, 0, 0, 0, true);
        }

        public static List<LibraryManifestChunkPacket> BuildManifestChunks(
            int libraryRevision,
            IReadOnlyList<LibraryManifestEntry> entries)
        {
            var result = new List<LibraryManifestChunkPacket>();
            int chunkSize = OnlineProtocolConstants.MAX_LIBRARY_CHUNK_ENTRIES;
            int totalChunks = Math.Max(1, (entries.Count + chunkSize - 1) / chunkSize);

            for (int c = 0; c < totalChunks; c++)
            {
                var pkt = new LibraryManifestChunkPacket
                {
                    LibraryRevision = libraryRevision,
                    ChunkIndex = (ushort) c,
                    TotalChunks = (ushort) totalChunks,
                };
                int start = c * chunkSize;
                int end = Math.Min(entries.Count, start + chunkSize);
                for (int i = start; i < end; i++) pkt.Entries.Add(entries[i]);
                result.Add(pkt);
            }

            return result;
        }

        public static ushort GameModeToBit(GameMode mode) => mode switch
        {
            GameMode.FiveFretGuitar => 1 << 0,
            GameMode.SixFretGuitar  => 1 << 1,
            GameMode.FourLaneDrums  => 1 << 2,
            GameMode.FiveLaneDrums  => 1 << 3,
            GameMode.EliteDrums     => 1 << 4,
            GameMode.ProGuitar      => 1 << 5,
            GameMode.ProKeys        => 1 << 6,
            GameMode.Vocals         => 1 << 7,
            GameMode.PartyVocals    => 1 << 8,
            _                       => 0,
        };

        public static ushort ComputePlayableModeMask(SongEntry song)
        {
            ushort mask = 0;
            if (song.HasInstrument(Instrument.FiveFretGuitar) || song.HasInstrument(Instrument.FiveFretBass) ||
                song.HasInstrument(Instrument.FiveFretRhythm) || song.HasInstrument(Instrument.FiveFretCoopGuitar) ||
                song.HasInstrument(Instrument.Keys))
                mask |= GameModeToBit(GameMode.FiveFretGuitar);

            if (song.HasInstrument(Instrument.SixFretGuitar) || song.HasInstrument(Instrument.SixFretBass) ||
                song.HasInstrument(Instrument.SixFretRhythm) || song.HasInstrument(Instrument.SixFretCoopGuitar) ||
                song.HasInstrument(Instrument.SixLaneKeys))
                mask |= GameModeToBit(GameMode.SixFretGuitar);

            if (song.HasInstrument(Instrument.FourLaneDrums) || song.HasInstrument(Instrument.ProDrums))
                mask |= GameModeToBit(GameMode.FourLaneDrums);

            if (song.HasInstrument(Instrument.FiveLaneDrums))
                mask |= GameModeToBit(GameMode.FiveLaneDrums);

            if (song.HasInstrument(Instrument.EliteDrums))
                mask |= GameModeToBit(GameMode.EliteDrums);

            if (song.HasInstrument(Instrument.ProGuitar_17Fret) || song.HasInstrument(Instrument.ProGuitar_22Fret) ||
                song.HasInstrument(Instrument.ProBass_17Fret) || song.HasInstrument(Instrument.ProBass_22Fret))
                mask |= GameModeToBit(GameMode.ProGuitar);

            if (song.HasInstrument(Instrument.ProKeys) || song.HasInstrument(Instrument.Keys))
                mask |= GameModeToBit(GameMode.ProKeys);

            if (song.HasInstrument(Instrument.Vocals) || song.HasInstrument(Instrument.Harmony))
                mask |= GameModeToBit(GameMode.Vocals);

            if (song.HasInstrument(Instrument.PartyVocals) || song.HasInstrument(Instrument.Vocals) || song.HasInstrument(Instrument.Harmony))
                mask |= GameModeToBit(GameMode.PartyVocals);

            return mask;
        }

        public static uint ComputeFnv1a32(string? input)
        {
            if (string.IsNullOrWhiteSpace(input))
            {
                return 0;
            }

            const uint FNV_OFFSET = 2166136261u;
            const uint FNV_PRIME = 16777619u;
            uint hash = FNV_OFFSET;
            string norm = input.Trim().ToLowerInvariant();
            for (int i = 0; i < norm.Length; i++)
            {
                char ch = norm[i];
                if (char.IsLetterOrDigit(ch))
                {
                    hash ^= ch;
                    hash *= FNV_PRIME;
                }
            }

            return hash == 0 ? 1u : hash;
        }

        public static int CountBits(byte mask)
        {
            int count = 0;
            byte v = mask;
            while (v != 0)
            {
                v &= (byte) (v - 1);
                count++;
            }

            return count;
        }
    }
}
