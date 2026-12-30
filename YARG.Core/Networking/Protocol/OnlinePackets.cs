using System;
using System.Collections.Generic;
using YARG.Core.Engine;
using YARG.Core.Game;
using YARG.Core.Song;

namespace YARG.Core.Networking.Protocol
{
    public static class OnlineProtocolConstants
    {
        public const byte PROTOCOL_VERSION = 1;
        public const string CONNECTION_PREFIX = "FretShift.Online.v1|";
        public const int MAX_CONNECTED_PEERS = 4; // Host + up to 3 remote PCs = 4 peers (up to 8 seats total)
        public const int MAX_TOTAL_SEATS = 8;
        public const int MAX_SIMULTANEOUS_VOCALISTS = 2;
        public const string MAX_VOCALISTS_NOTICE = "Max 2 vocalists on stage (unseat one to swap)";
        public const int MAX_LIBRARY_CHUNK_ENTRIES = 36; // <= ~1,120 bytes (safely under 1280B Tailscale MTU)
        public const int DEFAULT_TELEMETRY_HZ = 20;
        public const int INPUT_BATCH_SEND_HZ = 30; // ~33 ms cadence with rolling ~160 ms redundancy
        public const double INPUT_REDUNDANCY_WINDOW_SEC = 0.16;
        public const uint LAN_BEACON_MAGIC = 0x46534C42; // "FSLB"
    }

    public enum OnlinePacketType : byte
    {
        PlayerHello = 1,
        LobbyState = 2,
        SeatUpdate = 3,
        NetworkBandSnapshot = 4,
        LibraryManifestChunk = 5,
        SharedLibrarySummary = 6,
        LobbySongState = 7,
        LoadSongCommand = 8,
        PeerLoadState = 9,
        SongStart = 10,
        PlayerTelemetry = 11,
        BandCriticalEvent = 12,
        PauseState = 13,
        SongCompletionReport = 14,
        SongOutcome = 15,
        TourGigResult = 16,
        WagerOptIn = 17,
        ClockPing = 18,
        ClockPong = 19,
        NoticeToast = 20,
        PeerActivityUpdate = 21,
        SongSuggestion = 22,
        DynamicTourSnapshotChunk = 23,

        // Reserved for Phase B (60 Hz 16B GameInput batches) & Phase C (5 ms live audio)
        InputFrameBatch = 30,
        LiveAudioFrame = 40,
    }

    public enum OnlinePeerActivity : byte
    {
        InMainMenu = 0,
        InLobby = 1,
        InTourHub = 2,
        InQuickplay = 3,
        InGearShop = 4,
        InSettings = 5,
        InDifficultySelect = 6,
        InGameplay = 7,
        InScoreScreen = 8,
    }

    public enum OnlineLobbyPhase : byte
    {
        InMenus = 0,
        DifficultySelect = 1,
        LoadingSong = 2,
        InGameplay = 3,
        ScoreScreen = 4,
    }

    public enum OnlinePeerLoadPhase : byte
    {
        Idle = 0,
        LoadingAssets = 1,
        TuningInstrument = 2,
        ReadyToStart = 3,
        MissingSongError = 4,
    }

    public enum OnlineWagerMode : byte
    {
        HostBacked = 0,
        OptionalGuestMatch = 1,
    }

    [Flags]
    public enum TelemetryFlags : byte
    {
        None = 0,
        IsStarPowerActive = 1 << 0,
        IsStemMuted = 1 << 1,
        IsFailed = 1 << 2,
        IsFcAlive = 1 << 3,
        InSolo = 1 << 4,
        ScoreValid = 1 << 5,
    }

    public enum BandCriticalEventKind : byte
    {
        StarPowerToggle = 1,
        UnisonPhraseHit = 2,
        UnisonAwarded = 3,
        PlayerFailed = 4,
        StarPowerReviveRequest = 5,
        BandReviveBroadcast = 6,
        BandSongFailed = 7,
    }

    public enum PauseActionKind : byte
    {
        Pause = 1,
        ResumeCountdown = 2,
        RestartSong = 3,
        AbortToMenu = 4,
        ClientPauseRequest = 5,
    }

    public enum LiveAudioStreamKind : byte
    {
        None = 0,
        RealGuitar = 1,
        Vocals = 2,
    }

    public enum LiveAudioCodecKind : byte
    {
        ImaAdpcm4 = 0, // 0.0 ms lookahead, 124 B / 5 ms @ 48 kHz (~220 kbps)
        Pcm16 = 1,     // 0.0 ms lookahead, 480 B / 5 ms @ 48 kHz (LAN HQ)
    }

    public enum LiveAudioListenMode : byte
    {
        Off = 0,     // Studio Stems Only (default)
        Mix50 = 1,   // Blend 50% studio stem + live audio
        Live100 = 2, // Full live audio (auto-ducks studio stem)
    }

    [Flags]
    public enum LiveAudioBroadcastFlags : byte
    {
        None = 0,
        RealGuitar = 1 << 0,
        Vocals = 1 << 1,
    }

    public sealed class NetSeatDescriptor
    {
        public byte SeatId;
        public int OwnerPeerId;
        public string DisplayName = string.Empty;
        public string EquippedBadgeId = string.Empty;
        public GameMode GameMode;
        public Instrument Instrument;
        public Difficulty Difficulty;
        public ulong Modifiers;
        public byte HarmonyIndex;
        public byte CapoDrop;
        public bool IsReady;
        public bool IsBot;
        public bool OptedIntoWager;
        public byte VocalMinMidi;
        public byte VocalMaxMidi;
        public byte VocalChartPreference;

        public void Serialize(NetBufferWriter w)
        {
            w.WriteByte(SeatId);
            w.WriteInt32(OwnerPeerId);
            w.WriteString(DisplayName, 64);
            w.WriteString(EquippedBadgeId, 64);
            w.WriteByte((byte) GameMode);
            w.WriteByte((byte) Instrument);
            w.WriteByte((byte) Difficulty);
            w.WriteUInt64(Modifiers);
            w.WriteByte(HarmonyIndex);
            w.WriteByte(CapoDrop);
            w.WriteBool(IsReady);
            w.WriteBool(IsBot);
            w.WriteBool(OptedIntoWager);
            w.WriteByte(VocalMinMidi);
            w.WriteByte(VocalMaxMidi);
            w.WriteByte(VocalChartPreference);
        }

        public static NetSeatDescriptor Deserialize(ref NetBufferReader r) => new()
        {
            SeatId = r.ReadByte(),
            OwnerPeerId = r.ReadInt32(),
            DisplayName = r.ReadString(64),
            EquippedBadgeId = r.ReadString(64),
            GameMode = (GameMode) r.ReadByte(),
            Instrument = (Instrument) r.ReadByte(),
            Difficulty = (Difficulty) r.ReadByte(),
            Modifiers = r.ReadUInt64(),
            HarmonyIndex = r.ReadByte(),
            CapoDrop = r.ReadByte(),
            IsReady = r.ReadBool(),
            IsBot = r.ReadBool(),
            OptedIntoWager = r.ReadBool(),
            VocalMinMidi = r.ReadByte(),
            VocalMaxMidi = r.ReadByte(),
            VocalChartPreference = r.ReadByte(),
        };

        public NetSeatDescriptor Clone() => new()
        {
            SeatId = SeatId,
            OwnerPeerId = OwnerPeerId,
            DisplayName = DisplayName,
            EquippedBadgeId = EquippedBadgeId,
            GameMode = GameMode,
            Instrument = Instrument,
            Difficulty = Difficulty,
            Modifiers = Modifiers,
            HarmonyIndex = HarmonyIndex,
            CapoDrop = CapoDrop,
            IsReady = IsReady,
            IsBot = IsBot,
            OptedIntoWager = OptedIntoWager,
            VocalMinMidi = VocalMinMidi,
            VocalMaxMidi = VocalMaxMidi,
            VocalChartPreference = VocalChartPreference,
        };
    }

    public sealed class NetPeerSummary
    {
        public int PeerId;
        public string DisplayName = string.Empty;
        public string EquippedBadgeId = string.Empty;
        public int RttMs;
        public OnlinePeerLoadPhase LoadPhase;
        public bool IsHost;
        public int LibrarySongCount;
        public bool WagerOptIn;
        public byte LibrarySyncPercent = 100;
        public OnlinePeerActivity Activity = OnlinePeerActivity.InLobby;
        public bool IsReady = true;
        public byte PeerBitIndex;
        public LiveAudioBroadcastFlags LiveAudioBroadcast;

        public void Serialize(NetBufferWriter w)
        {
            w.WriteInt32(PeerId);
            w.WriteString(DisplayName, 64);
            w.WriteString(EquippedBadgeId, 64);
            w.WriteInt32(RttMs);
            w.WriteByte((byte) LoadPhase);
            w.WriteBool(IsHost);
            w.WriteInt32(LibrarySongCount);
            w.WriteBool(WagerOptIn);
            w.WriteByte(LibrarySyncPercent);
            w.WriteByte((byte) Activity);
            w.WriteBool(IsReady);
            w.WriteByte(PeerBitIndex);
            w.WriteByte((byte) LiveAudioBroadcast);
        }

        public static NetPeerSummary Deserialize(ref NetBufferReader r) => new()
        {
            PeerId = r.ReadInt32(),
            DisplayName = r.ReadString(64),
            EquippedBadgeId = r.ReadString(64),
            RttMs = r.ReadInt32(),
            LoadPhase = (OnlinePeerLoadPhase) r.ReadByte(),
            IsHost = r.ReadBool(),
            LibrarySongCount = r.ReadInt32(),
            WagerOptIn = r.ReadBool(),
            LibrarySyncPercent = r.ReadByte(),
            Activity = (OnlinePeerActivity) r.ReadByte(),
            IsReady = r.ReadBool(),
            PeerBitIndex = r.ReadByte(),
            LiveAudioBroadcast = (LiveAudioBroadcastFlags) r.ReadByte(),
        };
    }

    public sealed class PlayerHelloPacket
    {
        public Guid ClientInstanceId;
        public string DisplayName = string.Empty;
        public string EquippedBadgeId = string.Empty;
        public int LibrarySongCount;
        public List<NetSeatDescriptor> LocalSeats = new();

        public void Serialize(NetBufferWriter w)
        {
            w.WriteGuid(ClientInstanceId);
            w.WriteString(DisplayName, 64);
            w.WriteString(EquippedBadgeId, 64);
            w.WriteInt32(LibrarySongCount);
            int count = Math.Min(LocalSeats.Count, OnlineProtocolConstants.MAX_TOTAL_SEATS);
            w.WriteByte((byte) count);
            for (int i = 0; i < count; i++) LocalSeats[i].Serialize(w);
        }

        public static PlayerHelloPacket Deserialize(ref NetBufferReader r)
        {
            var pkt = new PlayerHelloPacket
            {
                ClientInstanceId = r.ReadGuid(),
                DisplayName = r.ReadString(64),
                EquippedBadgeId = r.ReadString(64),
                LibrarySongCount = r.ReadInt32(),
            };
            int count = r.ReadByte();
            for (int i = 0; i < count; i++) pkt.LocalSeats.Add(NetSeatDescriptor.Deserialize(ref r));
            return pkt;
        }
    }

    public sealed class SeatUpdatePacket
    {
        public List<NetSeatDescriptor> LocalSeats = new();

        public void Serialize(NetBufferWriter w)
        {
            int count = Math.Min(LocalSeats.Count, OnlineProtocolConstants.MAX_TOTAL_SEATS);
            w.WriteByte((byte) count);
            for (int i = 0; i < count; i++) LocalSeats[i].Serialize(w);
        }

        public static SeatUpdatePacket Deserialize(ref NetBufferReader r)
        {
            var pkt = new SeatUpdatePacket();
            int count = r.ReadByte();
            for (int i = 0; i < count; i++) pkt.LocalSeats.Add(NetSeatDescriptor.Deserialize(ref r));
            return pkt;
        }
    }

    public sealed class LobbyStatePacket
    {
        public Guid SessionId;
        public int AssignedPeerId;
        public int HostPeerId;
        public OnlineLobbyPhase Phase;
        public bool AllowClientPause;
        public OnlineWagerMode WagerMode;
        public string HostNotice = string.Empty;
        public List<NetPeerSummary> Peers = new();
        public List<NetSeatDescriptor> Seats = new();

        public void Serialize(NetBufferWriter w)
        {
            w.WriteGuid(SessionId);
            w.WriteInt32(AssignedPeerId);
            w.WriteInt32(HostPeerId);
            w.WriteByte((byte) Phase);
            w.WriteBool(AllowClientPause);
            w.WriteByte((byte) WagerMode);
            w.WriteString(HostNotice, 192);
            w.WriteByte((byte) Math.Min(Peers.Count, 16));
            for (int i = 0; i < Peers.Count && i < 16; i++) Peers[i].Serialize(w);
            w.WriteByte((byte) Math.Min(Seats.Count, 16));
            for (int i = 0; i < Seats.Count && i < 16; i++) Seats[i].Serialize(w);
        }

        public static LobbyStatePacket Deserialize(ref NetBufferReader r)
        {
            var pkt = new LobbyStatePacket
            {
                SessionId = r.ReadGuid(),
                AssignedPeerId = r.ReadInt32(),
                HostPeerId = r.ReadInt32(),
                Phase = (OnlineLobbyPhase) r.ReadByte(),
                AllowClientPause = r.ReadBool(),
                WagerMode = (OnlineWagerMode) r.ReadByte(),
                HostNotice = r.ReadString(192),
            };
            int pCount = r.ReadByte();
            for (int i = 0; i < pCount; i++) pkt.Peers.Add(NetPeerSummary.Deserialize(ref r));
            int sCount = r.ReadByte();
            for (int i = 0; i < sCount; i++) pkt.Seats.Add(NetSeatDescriptor.Deserialize(ref r));
            return pkt;
        }
    }

    /// <summary>
    /// Host-replicated Band Tour snapshot held strictly in-memory on Guest machines
    /// (never inserted into Guest local accounts.db).
    /// </summary>
    public sealed class NetworkBandSnapshotPacket
    {
        public Guid BandId;
        public string BandName = string.Empty;
        public string FounderDisplayName = string.Empty;
        public int CurrentEra = 1;
        public int TransportTier;
        public long TotalFans;
        public long ArenaXp;
        public long SessionProXp;
        public int TotalSongsPlayed;
        public int TotalGigsCompleted;
        public List<string> PassedGigIds = new();

        // Active Tour Gig state (empty GigId when browsing Quickplay/Hub)
        public string ActiveGigId = string.Empty;
        public string ActiveGigName = string.Empty;
        public string ActiveVenueId = string.Empty;
        public bool ActiveGigIsWager;
        public long ActiveGigWagerBuyIn;
        public long ActiveGigBonusCash;
        public long ActiveGigBonusFans;
        public int ActiveGigForgeTokens;
        public byte ActiveGigModifiersMask; // bitmask of GigModifierKind
        public int ActiveGigSongIndex;
        public int ActiveGigTotalSongs;
        public List<HashWrapper> RolledSetlistHashes = new();

        // Stage 1 Modular Multi-Tour Commitment & Completed Tour unlocks (in-memory on Guests)
        public string ActiveTourId = string.Empty;
        public string ActiveTourName = string.Empty;
        public string ActiveTourTag = string.Empty;
        public bool ActiveTourIsDynamic;
        public List<string> CompletedTourIds = new();
        public List<string> CompletedTourTags = new();

        public void Serialize(NetBufferWriter w)
        {
            w.WriteGuid(BandId);
            w.WriteString(BandName, 64);
            w.WriteString(FounderDisplayName, 64);
            w.WriteInt32(CurrentEra);
            w.WriteInt32(TransportTier);
            w.WriteInt64(TotalFans);
            w.WriteInt64(ArenaXp);
            w.WriteInt64(SessionProXp);
            w.WriteInt32(TotalSongsPlayed);
            w.WriteInt32(TotalGigsCompleted);

            int passedCount = Math.Min(PassedGigIds.Count, 256);
            w.WriteUInt16((ushort) passedCount);
            for (int i = 0; i < passedCount; i++) w.WriteString(PassedGigIds[i], 64);

            w.WriteString(ActiveGigId, 64);
            w.WriteString(ActiveGigName, 96);
            w.WriteString(ActiveVenueId, 64);
            w.WriteBool(ActiveGigIsWager);
            w.WriteInt64(ActiveGigWagerBuyIn);
            w.WriteInt64(ActiveGigBonusCash);
            w.WriteInt64(ActiveGigBonusFans);
            w.WriteInt32(ActiveGigForgeTokens);
            w.WriteByte(ActiveGigModifiersMask);
            w.WriteInt32(ActiveGigSongIndex);
            w.WriteInt32(ActiveGigTotalSongs);

            int setCount = Math.Min(RolledSetlistHashes.Count, 64);
            w.WriteByte((byte) setCount);
            for (int i = 0; i < setCount; i++) w.WriteHash(RolledSetlistHashes[i]);

            w.WriteString(ActiveTourId, 64);
            w.WriteString(ActiveTourName, 96);
            w.WriteString(ActiveTourTag, 64);
            w.WriteBool(ActiveTourIsDynamic);

            int completedTourCount = Math.Min(CompletedTourIds.Count, 64);
            w.WriteByte((byte) completedTourCount);
            for (int i = 0; i < completedTourCount; i++) w.WriteString(CompletedTourIds[i], 64);

            int completedTagCount = Math.Min(CompletedTourTags.Count, 64);
            w.WriteByte((byte) completedTagCount);
            for (int i = 0; i < completedTagCount; i++) w.WriteString(CompletedTourTags[i], 64);
        }

        public static NetworkBandSnapshotPacket Deserialize(ref NetBufferReader r)
        {
            var pkt = new NetworkBandSnapshotPacket
            {
                BandId = r.ReadGuid(),
                BandName = r.ReadString(64),
                FounderDisplayName = r.ReadString(64),
                CurrentEra = r.ReadInt32(),
                TransportTier = r.ReadInt32(),
                TotalFans = r.ReadInt64(),
                ArenaXp = r.ReadInt64(),
                SessionProXp = r.ReadInt64(),
                TotalSongsPlayed = r.ReadInt32(),
                TotalGigsCompleted = r.ReadInt32(),
            };
            int passedCount = r.ReadUInt16();
            for (int i = 0; i < passedCount; i++) pkt.PassedGigIds.Add(r.ReadString(64));

            pkt.ActiveGigId = r.ReadString(64);
            pkt.ActiveGigName = r.ReadString(96);
            pkt.ActiveVenueId = r.ReadString(64);
            pkt.ActiveGigIsWager = r.ReadBool();
            pkt.ActiveGigWagerBuyIn = r.ReadInt64();
            pkt.ActiveGigBonusCash = r.ReadInt64();
            pkt.ActiveGigBonusFans = r.ReadInt64();
            pkt.ActiveGigForgeTokens = r.ReadInt32();
            pkt.ActiveGigModifiersMask = r.ReadByte();
            pkt.ActiveGigSongIndex = r.ReadInt32();
            pkt.ActiveGigTotalSongs = r.ReadInt32();

            int setCount = r.ReadByte();
            for (int i = 0; i < setCount; i++) pkt.RolledSetlistHashes.Add(r.ReadHash());

            pkt.ActiveTourId = r.ReadString(64);
            pkt.ActiveTourName = r.ReadString(96);
            pkt.ActiveTourTag = r.ReadString(64);
            pkt.ActiveTourIsDynamic = r.ReadBool();

            int completedTourCount = r.ReadByte();
            for (int i = 0; i < completedTourCount; i++) pkt.CompletedTourIds.Add(r.ReadString(64));

            int completedTagCount = r.ReadByte();
            for (int i = 0; i < completedTagCount; i++) pkt.CompletedTourTags.Add(r.ReadString(64));
            return pkt;
        }
    }

    public readonly struct LibraryManifestEntry
    {
        public readonly HashWrapper Hash;
        public readonly ushort PlayableModeMask;
        public readonly uint NormalizedTitleArtistHash;
        public readonly uint RealGuitarTabHash;

        public LibraryManifestEntry(
            HashWrapper hash,
            ushort playableModeMask,
            uint normalizedTitleArtistHash,
            uint realGuitarTabHash = 0)
        {
            Hash = hash;
            PlayableModeMask = playableModeMask;
            NormalizedTitleArtistHash = normalizedTitleArtistHash;
            RealGuitarTabHash = realGuitarTabHash;
        }
    }

    public sealed class LibraryManifestChunkPacket
    {
        public int LibraryRevision;
        public ushort ChunkIndex;
        public ushort TotalChunks;
        public List<LibraryManifestEntry> Entries = new();

        public void Serialize(NetBufferWriter w)
        {
            w.WriteInt32(LibraryRevision);
            w.WriteUInt16(ChunkIndex);
            w.WriteUInt16(TotalChunks);
            int count = Math.Min(Entries.Count, OnlineProtocolConstants.MAX_LIBRARY_CHUNK_ENTRIES);
            w.WriteUInt16((ushort) count);
            for (int i = 0; i < count; i++)
            {
                var e = Entries[i];
                w.WriteHash(e.Hash);
                w.WriteUInt16(e.PlayableModeMask);
                w.WriteUInt32(e.NormalizedTitleArtistHash);
                w.WriteUInt32(e.RealGuitarTabHash);
            }
        }

        public static LibraryManifestChunkPacket Deserialize(ref NetBufferReader r)
        {
            var pkt = new LibraryManifestChunkPacket
            {
                LibraryRevision = r.ReadInt32(),
                ChunkIndex = r.ReadUInt16(),
                TotalChunks = r.ReadUInt16(),
            };
            int count = r.ReadUInt16();
            for (int i = 0; i < count; i++)
            {
                var hash = r.ReadHash();
                ushort modeMask = r.ReadUInt16();
                uint titleHash = r.ReadUInt32();
                uint rgHash = r.ReadUInt32();
                pkt.Entries.Add(new LibraryManifestEntry(hash, modeMask, titleHash, rgHash));
            }

            return pkt;
        }
    }

    public readonly struct SharedSongOwnershipEntry
    {
        public readonly HashWrapper Hash;
        public readonly byte PeerOwnershipMask;
        public readonly byte AlternateChartMask;
        public readonly ushort SharedPlayableModeMask;
        public readonly bool RealGuitarTabConsistent;

        public SharedSongOwnershipEntry(
            HashWrapper hash,
            byte peerOwnershipMask,
            byte alternateChartMask,
            ushort sharedPlayableModeMask,
            bool realGuitarTabConsistent)
        {
            Hash = hash;
            PeerOwnershipMask = peerOwnershipMask;
            AlternateChartMask = alternateChartMask;
            SharedPlayableModeMask = sharedPlayableModeMask;
            RealGuitarTabConsistent = realGuitarTabConsistent;
        }
    }

    public sealed class SharedLibrarySummaryPacket
    {
        public int SummaryRevision;
        public byte ConnectedPeersMask;
        public ushort ChunkIndex;
        public ushort TotalChunks;
        public List<SharedSongOwnershipEntry> Entries = new();

        public void Serialize(NetBufferWriter w)
        {
            w.WriteInt32(SummaryRevision);
            w.WriteByte(ConnectedPeersMask);
            w.WriteUInt16(ChunkIndex);
            w.WriteUInt16(TotalChunks);
            int count = Math.Min(Entries.Count, OnlineProtocolConstants.MAX_LIBRARY_CHUNK_ENTRIES);
            w.WriteUInt16((ushort) count);
            for (int i = 0; i < count; i++)
            {
                var e = Entries[i];
                w.WriteHash(e.Hash);
                w.WriteByte(e.PeerOwnershipMask);
                w.WriteByte(e.AlternateChartMask);
                w.WriteUInt16(e.SharedPlayableModeMask);
                w.WriteBool(e.RealGuitarTabConsistent);
            }
        }

        public static SharedLibrarySummaryPacket Deserialize(ref NetBufferReader r)
        {
            var pkt = new SharedLibrarySummaryPacket
            {
                SummaryRevision = r.ReadInt32(),
                ConnectedPeersMask = r.ReadByte(),
                ChunkIndex = r.ReadUInt16(),
                TotalChunks = r.ReadUInt16(),
            };
            int count = r.ReadUInt16();
            for (int i = 0; i < count; i++)
            {
                pkt.Entries.Add(new SharedSongOwnershipEntry(
                    r.ReadHash(),
                    r.ReadByte(),
                    r.ReadByte(),
                    r.ReadUInt16(),
                    r.ReadBool()));
            }

            return pkt;
        }
    }

    public sealed class LobbySongStatePacket
    {
        public bool HasSong;
        public HashWrapper SongHash;
        public string SongTitle = string.Empty;
        public string SongArtist = string.Empty;
        public float SongSpeed = 1.0f;
        public sbyte TransposeSemitones;
        public byte NoFailMode;
        public byte PeerOwnershipMask;
        public byte AlternateChartMask;
        public bool IsTourGigSong;

        public void Serialize(NetBufferWriter w)
        {
            w.WriteBool(HasSong);
            w.WriteHash(SongHash);
            w.WriteString(SongTitle, 128);
            w.WriteString(SongArtist, 128);
            w.WriteSingle(SongSpeed);
            w.WriteSByte(TransposeSemitones);
            w.WriteByte(NoFailMode);
            w.WriteByte(PeerOwnershipMask);
            w.WriteByte(AlternateChartMask);
            w.WriteBool(IsTourGigSong);
        }

        public static LobbySongStatePacket Deserialize(ref NetBufferReader r) => new()
        {
            HasSong = r.ReadBool(),
            SongHash = r.ReadHash(),
            SongTitle = r.ReadString(128),
            SongArtist = r.ReadString(128),
            SongSpeed = r.ReadSingle(),
            TransposeSemitones = r.ReadSByte(),
            NoFailMode = r.ReadByte(),
            PeerOwnershipMask = r.ReadByte(),
            AlternateChartMask = r.ReadByte(),
            IsTourGigSong = r.ReadBool(),
        };
    }

    public sealed class LoadSongCommandPacket
    {
        public Guid RunId;
        public HashWrapper SongHash;
        public float SongSpeed = 1.0f;
        public sbyte TransposeSemitones;
        public byte NoFailMode;
        public bool ForceNoSafetyNet;
        public bool RowdyCrowd;
        public byte VocalChartSelection; // locked from vocal leader so all vocalists share Solo vs Harmonies
        public bool IsTourGigSong;
        public string ActiveGigId = string.Empty;

        public void Serialize(NetBufferWriter w)
        {
            w.WriteGuid(RunId);
            w.WriteHash(SongHash);
            w.WriteSingle(SongSpeed);
            w.WriteSByte(TransposeSemitones);
            w.WriteByte(NoFailMode);
            w.WriteBool(ForceNoSafetyNet);
            w.WriteBool(RowdyCrowd);
            w.WriteByte(VocalChartSelection);
            w.WriteBool(IsTourGigSong);
            w.WriteString(ActiveGigId, 64);
        }

        public static LoadSongCommandPacket Deserialize(ref NetBufferReader r) => new()
        {
            RunId = r.ReadGuid(),
            SongHash = r.ReadHash(),
            SongSpeed = r.ReadSingle(),
            TransposeSemitones = r.ReadSByte(),
            NoFailMode = r.ReadByte(),
            ForceNoSafetyNet = r.ReadBool(),
            RowdyCrowd = r.ReadBool(),
            VocalChartSelection = r.ReadByte(),
            IsTourGigSong = r.ReadBool(),
            ActiveGigId = r.ReadString(64),
        };
    }

    public sealed class SeatLoadStarInfo
    {
        public byte SeatId;
        public int[] StarThresholds = new int[6];
        public EngineManager.EngineContainer.ChartStarPowerPresence StarPowerPresence;
        public List<uint> UnisonPhraseStartTicks = new();
        public byte CapoDrop;

        public void Serialize(NetBufferWriter w)
        {
            w.WriteByte(SeatId);
            for (int i = 0; i < 6; i++)
            {
                w.WriteInt32(i < StarThresholds.Length ? StarThresholds[i] : 0);
            }

            w.WriteByte((byte) StarPowerPresence);
            int uCount = Math.Min(UnisonPhraseStartTicks.Count, 128);
            w.WriteUInt16((ushort) uCount);
            for (int i = 0; i < uCount; i++) w.WriteUInt32(UnisonPhraseStartTicks[i]);
            w.WriteByte(CapoDrop);
        }

        public static SeatLoadStarInfo Deserialize(ref NetBufferReader r)
        {
            var info = new SeatLoadStarInfo { SeatId = r.ReadByte() };
            for (int i = 0; i < 6; i++) info.StarThresholds[i] = r.ReadInt32();
            info.StarPowerPresence = (EngineManager.EngineContainer.ChartStarPowerPresence) r.ReadByte();
            int uCount = r.ReadUInt16();
            for (int i = 0; i < uCount; i++) info.UnisonPhraseStartTicks.Add(r.ReadUInt32());
            info.CapoDrop = r.ReadByte();
            return info;
        }
    }

    public sealed class PeerLoadStatePacket
    {
        public Guid RunId;
        public OnlinePeerLoadPhase LoadPhase;
        public string DetailMessage = string.Empty;
        public List<SeatLoadStarInfo> SeatStarInfos = new();

        public void Serialize(NetBufferWriter w)
        {
            w.WriteGuid(RunId);
            w.WriteByte((byte) LoadPhase);
            w.WriteString(DetailMessage, 128);
            w.WriteByte((byte) Math.Min(SeatStarInfos.Count, 8));
            for (int i = 0; i < SeatStarInfos.Count && i < 8; i++) SeatStarInfos[i].Serialize(w);
        }

        public static PeerLoadStatePacket Deserialize(ref NetBufferReader r)
        {
            var pkt = new PeerLoadStatePacket
            {
                RunId = r.ReadGuid(),
                LoadPhase = (OnlinePeerLoadPhase) r.ReadByte(),
                DetailMessage = r.ReadString(128),
            };
            int count = r.ReadByte();
            for (int i = 0; i < count; i++) pkt.SeatStarInfos.Add(SeatLoadStarInfo.Deserialize(ref r));
            return pkt;
        }
    }

    public readonly struct PeerTimelineOffsetEntry
    {
        public readonly int PeerId;
        /// <summary>
        /// Day-1 Phase C hook: wall-clock start delay relative to BaseStartServerMonoMs.
        /// 0 ms in Phase A/B; +L_audio (+35..80 ms) for live-audio recipients in Phase C.
        /// </summary>
        public readonly short TimelineOffsetMs;

        public PeerTimelineOffsetEntry(int peerId, short timelineOffsetMs)
        {
            PeerId = peerId;
            TimelineOffsetMs = timelineOffsetMs;
        }
    }

    public readonly struct SeatCapoEntry
    {
        public readonly byte SeatId;
        public readonly byte CapoDrop;

        public SeatCapoEntry(byte seatId, byte capoDrop)
        {
            SeatId = seatId;
            CapoDrop = capoDrop;
        }
    }

    public sealed class SongStartPacket
    {
        public Guid RunId;
        public long BaseStartServerMonoMs;
        public int[] AuthoritativeBandStarThresholds = new int[6];
        public List<PeerTimelineOffsetEntry> PeerTimelineOffsets = new();
        public List<SeatCapoEntry> SeatCapoDrops = new();

        public short GetOffsetForPeer(int peerId)
        {
            for (int i = 0; i < PeerTimelineOffsets.Count; i++)
            {
                if (PeerTimelineOffsets[i].PeerId == peerId)
                {
                    return PeerTimelineOffsets[i].TimelineOffsetMs;
                }
            }

            return 0;
        }

        public byte GetCapoDropForSeat(byte seatId)
        {
            for (int i = 0; i < SeatCapoDrops.Count; i++)
            {
                if (SeatCapoDrops[i].SeatId == seatId)
                {
                    return SeatCapoDrops[i].CapoDrop;
                }
            }

            return 0;
        }

        public void Serialize(NetBufferWriter w)
        {
            w.WriteGuid(RunId);
            w.WriteInt64(BaseStartServerMonoMs);
            for (int i = 0; i < 6; i++)
            {
                w.WriteInt32(i < AuthoritativeBandStarThresholds.Length ? AuthoritativeBandStarThresholds[i] : 0);
            }

            w.WriteByte((byte) Math.Min(PeerTimelineOffsets.Count, 16));
            for (int i = 0; i < PeerTimelineOffsets.Count && i < 16; i++)
            {
                w.WriteInt32(PeerTimelineOffsets[i].PeerId);
                w.WriteInt16(PeerTimelineOffsets[i].TimelineOffsetMs);
            }

            w.WriteByte((byte) Math.Min(SeatCapoDrops.Count, 16));
            for (int i = 0; i < SeatCapoDrops.Count && i < 16; i++)
            {
                w.WriteByte(SeatCapoDrops[i].SeatId);
                w.WriteByte(SeatCapoDrops[i].CapoDrop);
            }
        }

        public static SongStartPacket Deserialize(ref NetBufferReader r)
        {
            var pkt = new SongStartPacket
            {
                RunId = r.ReadGuid(),
                BaseStartServerMonoMs = r.ReadInt64(),
            };
            for (int i = 0; i < 6; i++) pkt.AuthoritativeBandStarThresholds[i] = r.ReadInt32();
            int count = r.ReadByte();
            for (int i = 0; i < count; i++)
            {
                pkt.PeerTimelineOffsets.Add(new PeerTimelineOffsetEntry(r.ReadInt32(), r.ReadInt16()));
            }

            int capoCount = r.ReadByte();
            for (int i = 0; i < capoCount; i++)
            {
                pkt.SeatCapoDrops.Add(new SeatCapoEntry(r.ReadByte(), r.ReadByte()));
            }

            return pkt;
        }
    }

    /// <summary>
    /// Phase B sequenced GameInput item (20 bytes on wire: exact Time, Action, bit-preserved RawValue).
    /// Covers all 9 YARG GameModes: 5F/6F Guitar, 4L/5L/Elite Drums, Pro/5L Keys, Vocals/Harmonies, Real Guitar/Bass.
    /// </summary>
    public readonly struct SequencedNetInput
    {
        public readonly uint InputSeq;
        public readonly double Time;
        public readonly int Action;
        public readonly int RawValue;

        public SequencedNetInput(uint inputSeq, double time, int action, int rawValue)
        {
            InputSeq = inputSeq;
            Time = time;
            Action = action;
            RawValue = rawValue;
        }

        public void Serialize(NetBufferWriter w)
        {
            w.WriteUInt32(InputSeq);
            w.WriteDouble(Time);
            w.WriteInt32(Action);
            w.WriteInt32(RawValue);
        }

        public static SequencedNetInput Deserialize(ref NetBufferReader r) =>
            new(r.ReadUInt32(), r.ReadDouble(), r.ReadInt32(), r.ReadInt32());
    }

    /// <summary>
    /// Phase B rolling-redundancy GameInput batch sent over UnreliableFast (<= 976 bytes, safely under 1280B Tailscale MTU).
    /// </summary>
    public sealed class InputFrameBatchPacket
    {
        public const int MAX_INPUTS_PER_BATCH = 48; // 14B header + 48 * 20B = 974 bytes max

        public byte SeatId;
        public ushort BatchSeq;
        public ushort Generation; // Incremented on pause/rewind reset so stale pre-rewind packets are discarded
        public double ConfirmedFrontierTime;
        public List<SequencedNetInput> Inputs = new();

        public void Serialize(NetBufferWriter w)
        {
            w.WriteByte(SeatId);
            w.WriteUInt16(BatchSeq);
            w.WriteUInt16(Generation);
            w.WriteDouble(ConfirmedFrontierTime);
            int count = Math.Min(Inputs.Count, MAX_INPUTS_PER_BATCH);
            w.WriteByte((byte) count);
            for (int i = 0; i < count; i++)
            {
                Inputs[i].Serialize(w);
            }
        }

        public static InputFrameBatchPacket Deserialize(ref NetBufferReader r)
        {
            var pkt = new InputFrameBatchPacket
            {
                SeatId = r.ReadByte(),
                BatchSeq = r.ReadUInt16(),
                Generation = r.ReadUInt16(),
                ConfirmedFrontierTime = r.ReadDouble(),
            };
            int count = Math.Min((int) r.ReadByte(), MAX_INPUTS_PER_BATCH);
            if (count > 0)
            {
                pkt.Inputs.Capacity = count;
                for (int i = 0; i < count; i++)
                {
                    pkt.Inputs.Add(SequencedNetInput.Deserialize(ref r));
                }
            }

            return pkt;
        }
    }

    /// <summary>
    /// 38-byte per-seat 20 Hz gameplay telemetry payload (Phase A).
    /// </summary>
    public struct SeatTelemetrySnapshot
    {
        public byte SeatId;
        public int SongInputTimeMs;
        public int PersonalScore;
        public int PersonalBandBonusScore;
        public int Combo;
        public byte Multiplier;
        public byte StarPowerFillByte; // 0..255
        public byte HappinessByte;     // 0..255
        public TelemetryFlags Flags;
        public ushort NotesHit;
        public ushort NotesTotalSeen;

        public float StarPowerFill => StarPowerFillByte / 255f;
        public float Happiness => HappinessByte / 255f;

        public void Serialize(NetBufferWriter w)
        {
            w.WriteByte(SeatId);
            w.WriteInt32(SongInputTimeMs);
            w.WriteInt32(PersonalScore);
            w.WriteInt32(PersonalBandBonusScore);
            w.WriteInt32(Combo);
            w.WriteByte(Multiplier);
            w.WriteByte(StarPowerFillByte);
            w.WriteByte(HappinessByte);
            w.WriteByte((byte) Flags);
            w.WriteUInt16(NotesHit);
            w.WriteUInt16(NotesTotalSeen);
        }

        public static SeatTelemetrySnapshot Deserialize(ref NetBufferReader r) => new()
        {
            SeatId = r.ReadByte(),
            SongInputTimeMs = r.ReadInt32(),
            PersonalScore = r.ReadInt32(),
            PersonalBandBonusScore = r.ReadInt32(),
            Combo = r.ReadInt32(),
            Multiplier = r.ReadByte(),
            StarPowerFillByte = r.ReadByte(),
            HappinessByte = r.ReadByte(),
            Flags = (TelemetryFlags) r.ReadByte(),
            NotesHit = r.ReadUInt16(),
            NotesTotalSeen = r.ReadUInt16(),
        };
    }

    public sealed class PlayerTelemetryPacket
    {
        public ushort Sequence;
        public int AuthoritativeBandScore; // Populated when broadcast by Host
        public float AuthoritativeBandStars;
        public byte AuthoritativeBandHappinessByte;
        public byte ActiveBandMultiplier;
        public List<SeatTelemetrySnapshot> Seats = new();

        public void Serialize(NetBufferWriter w)
        {
            w.WriteUInt16(Sequence);
            w.WriteInt32(AuthoritativeBandScore);
            w.WriteSingle(AuthoritativeBandStars);
            w.WriteByte(AuthoritativeBandHappinessByte);
            w.WriteByte(ActiveBandMultiplier);
            w.WriteByte((byte) Math.Min(Seats.Count, 8));
            for (int i = 0; i < Seats.Count && i < 8; i++) Seats[i].Serialize(w);
        }

        public static PlayerTelemetryPacket Deserialize(ref NetBufferReader r)
        {
            var pkt = new PlayerTelemetryPacket
            {
                Sequence = r.ReadUInt16(),
                AuthoritativeBandScore = r.ReadInt32(),
                AuthoritativeBandStars = r.ReadSingle(),
                AuthoritativeBandHappinessByte = r.ReadByte(),
                ActiveBandMultiplier = r.ReadByte(),
            };
            int count = r.ReadByte();
            for (int i = 0; i < count; i++) pkt.Seats.Add(SeatTelemetrySnapshot.Deserialize(ref r));
            return pkt;
        }
    }

    public sealed class BandCriticalEventPacket
    {
        public BandCriticalEventKind Kind;
        public byte SeatId;
        public double SongInputTime;
        public int ParamInt; // PhraseStartTick for Unison, 1/0 for SP active, etc.

        public void Serialize(NetBufferWriter w)
        {
            w.WriteByte((byte) Kind);
            w.WriteByte(SeatId);
            w.WriteDouble(SongInputTime);
            w.WriteInt32(ParamInt);
        }

        public static BandCriticalEventPacket Deserialize(ref NetBufferReader r) => new()
        {
            Kind = (BandCriticalEventKind) r.ReadByte(),
            SeatId = r.ReadByte(),
            SongInputTime = r.ReadDouble(),
            ParamInt = r.ReadInt32(),
        };
    }

    public sealed class PauseStatePacket
    {
        public PauseActionKind Action;
        public int InitiatorPeerId;
        public string InitiatorName = string.Empty;
        public double PauseSongTime;
        public long ResumeAtServerMonoMs;

        public void Serialize(NetBufferWriter w)
        {
            w.WriteByte((byte) Action);
            w.WriteInt32(InitiatorPeerId);
            w.WriteString(InitiatorName, 64);
            w.WriteDouble(PauseSongTime);
            w.WriteInt64(ResumeAtServerMonoMs);
        }

        public static PauseStatePacket Deserialize(ref NetBufferReader r) => new()
        {
            Action = (PauseActionKind) r.ReadByte(),
            InitiatorPeerId = r.ReadInt32(),
            InitiatorName = r.ReadString(64),
            PauseSongTime = r.ReadDouble(),
            ResumeAtServerMonoMs = r.ReadInt64(),
        };
    }

    public sealed class FinalSeatScoreSummary
    {
        public byte SeatId;
        public int OwnerPeerId;
        public string DisplayName = string.Empty;
        public string EquippedBadgeId = string.Empty;
        public GameMode GameMode;
        public Instrument Instrument;
        public Difficulty Difficulty;
        public int PersonalScore;
        public int BandBonusScore;
        public int Stars; // 0..6
        public float Percent;
        public int NotesHit;
        public int TotalNotes;
        public int MaxCombo;
        public bool IsFc;
        public bool IsScoreValid;
        public int StarPowerRevives;

        public void Serialize(NetBufferWriter w)
        {
            w.WriteByte(SeatId);
            w.WriteInt32(OwnerPeerId);
            w.WriteString(DisplayName, 64);
            w.WriteString(EquippedBadgeId, 64);
            w.WriteByte((byte) GameMode);
            w.WriteByte((byte) Instrument);
            w.WriteByte((byte) Difficulty);
            w.WriteInt32(PersonalScore);
            w.WriteInt32(BandBonusScore);
            w.WriteInt32(Stars);
            w.WriteSingle(Percent);
            w.WriteInt32(NotesHit);
            w.WriteInt32(TotalNotes);
            w.WriteInt32(MaxCombo);
            w.WriteBool(IsFc);
            w.WriteBool(IsScoreValid);
            w.WriteInt32(StarPowerRevives);
        }

        public static FinalSeatScoreSummary Deserialize(ref NetBufferReader r) => new()
        {
            SeatId = r.ReadByte(),
            OwnerPeerId = r.ReadInt32(),
            DisplayName = r.ReadString(64),
            EquippedBadgeId = r.ReadString(64),
            GameMode = (GameMode) r.ReadByte(),
            Instrument = (Instrument) r.ReadByte(),
            Difficulty = (Difficulty) r.ReadByte(),
            PersonalScore = r.ReadInt32(),
            BandBonusScore = r.ReadInt32(),
            Stars = r.ReadInt32(),
            Percent = r.ReadSingle(),
            NotesHit = r.ReadInt32(),
            TotalNotes = r.ReadInt32(),
            MaxCombo = r.ReadInt32(),
            IsFc = r.ReadBool(),
            IsScoreValid = r.ReadBool(),
            StarPowerRevives = r.ReadInt32(),
        };
    }

    public sealed class SongCompletionReportPacket
    {
        public Guid RunId;
        public List<FinalSeatScoreSummary> LocalSeatResults = new();

        public void Serialize(NetBufferWriter w)
        {
            w.WriteGuid(RunId);
            w.WriteByte((byte) Math.Min(LocalSeatResults.Count, 8));
            for (int i = 0; i < LocalSeatResults.Count && i < 8; i++) LocalSeatResults[i].Serialize(w);
        }

        public static SongCompletionReportPacket Deserialize(ref NetBufferReader r)
        {
            var pkt = new SongCompletionReportPacket { RunId = r.ReadGuid() };
            int count = r.ReadByte();
            for (int i = 0; i < count; i++) pkt.LocalSeatResults.Add(FinalSeatScoreSummary.Deserialize(ref r));
            return pkt;
        }
    }

    public sealed class SongOutcomePacket
    {
        public Guid RunId;
        public HashWrapper SongHash;
        public string SongName = string.Empty;
        public int HumanBandSize;
        public int BandScore;
        public int BandStars;
        public bool AllHumansFc;
        public int BandRevives;
        public int UnisonPhrasesHit;
        public int TotalUnisonPhrases;
        public int SetlistSongsCompleted;
        public long HostFansEarned;
        public long HostArenaXpEarned;
        public long HostSessionProXpEarned;
        public int HostNewEra;
        public List<FinalSeatScoreSummary> AllSeatResults = new();

        public void Serialize(NetBufferWriter w)
        {
            w.WriteGuid(RunId);
            w.WriteHash(SongHash);
            w.WriteString(SongName, 128);
            w.WriteInt32(HumanBandSize);
            w.WriteInt32(BandScore);
            w.WriteInt32(BandStars);
            w.WriteBool(AllHumansFc);
            w.WriteInt32(BandRevives);
            w.WriteInt32(UnisonPhrasesHit);
            w.WriteInt32(TotalUnisonPhrases);
            w.WriteInt32(SetlistSongsCompleted);
            w.WriteInt64(HostFansEarned);
            w.WriteInt64(HostArenaXpEarned);
            w.WriteInt64(HostSessionProXpEarned);
            w.WriteInt32(HostNewEra);
            w.WriteByte((byte) Math.Min(AllSeatResults.Count, 16));
            for (int i = 0; i < AllSeatResults.Count && i < 16; i++) AllSeatResults[i].Serialize(w);
        }

        public static SongOutcomePacket Deserialize(ref NetBufferReader r)
        {
            var pkt = new SongOutcomePacket
            {
                RunId = r.ReadGuid(),
                SongHash = r.ReadHash(),
                SongName = r.ReadString(128),
                HumanBandSize = r.ReadInt32(),
                BandScore = r.ReadInt32(),
                BandStars = r.ReadInt32(),
                AllHumansFc = r.ReadBool(),
                BandRevives = r.ReadInt32(),
                UnisonPhrasesHit = r.ReadInt32(),
                TotalUnisonPhrases = r.ReadInt32(),
                SetlistSongsCompleted = r.ReadInt32(),
                HostFansEarned = r.ReadInt64(),
                HostArenaXpEarned = r.ReadInt64(),
                HostSessionProXpEarned = r.ReadInt64(),
                HostNewEra = r.ReadInt32(),
            };
            int count = r.ReadByte();
            for (int i = 0; i < count; i++) pkt.AllSeatResults.Add(FinalSeatScoreSummary.Deserialize(ref r));
            return pkt;
        }
    }

    public sealed class TourGigResultPacket
    {
        public string GigId = string.Empty;
        public string GigName = string.Empty;
        public bool Passed;
        public bool Aborted;
        public bool IsWager;
        public long WagerBuyIn;
        public float AverageStars;
        public float AveragePercent;
        public long HostBonusCash;
        public long GuestSessionCutCash;
        public long BonusFans;
        public int FullForgeTokensAwarded;
        public int GuestSessionForgeTokens;
        public int HostNewEra;
        public int HostNewTransport;

        // Whole-Tour Completion finale bonus + Tour-Gated Shop unlock tag (Stage 1)
        public bool TourCompleted;
        public string CompletedTourId = string.Empty;
        public string CompletedTourName = string.Empty;
        public long TourCompletionBonusCash;
        public long TourCompletionBonusFans;
        public int TourCompletionForgeTokens;
        public string UnlockedShopTag = string.Empty;

        public void Serialize(NetBufferWriter w)
        {
            w.WriteString(GigId, 64);
            w.WriteString(GigName, 96);
            w.WriteBool(Passed);
            w.WriteBool(Aborted);
            w.WriteBool(IsWager);
            w.WriteInt64(WagerBuyIn);
            w.WriteSingle(AverageStars);
            w.WriteSingle(AveragePercent);
            w.WriteInt64(HostBonusCash);
            w.WriteInt64(GuestSessionCutCash);
            w.WriteInt64(BonusFans);
            w.WriteInt32(FullForgeTokensAwarded);
            w.WriteInt32(GuestSessionForgeTokens);
            w.WriteInt32(HostNewEra);
            w.WriteInt32(HostNewTransport);

            w.WriteBool(TourCompleted);
            w.WriteString(CompletedTourId, 64);
            w.WriteString(CompletedTourName, 96);
            w.WriteInt64(TourCompletionBonusCash);
            w.WriteInt64(TourCompletionBonusFans);
            w.WriteInt32(TourCompletionForgeTokens);
            w.WriteString(UnlockedShopTag, 64);
        }

        public static TourGigResultPacket Deserialize(ref NetBufferReader r) => new()
        {
            GigId = r.ReadString(64),
            GigName = r.ReadString(96),
            Passed = r.ReadBool(),
            Aborted = r.ReadBool(),
            IsWager = r.ReadBool(),
            WagerBuyIn = r.ReadInt64(),
            AverageStars = r.ReadSingle(),
            AveragePercent = r.ReadSingle(),
            HostBonusCash = r.ReadInt64(),
            GuestSessionCutCash = r.ReadInt64(),
            BonusFans = r.ReadInt64(),
            FullForgeTokensAwarded = r.ReadInt32(),
            GuestSessionForgeTokens = r.ReadInt32(),
            HostNewEra = r.ReadInt32(),
            HostNewTransport = r.ReadInt32(),
            TourCompleted = r.ReadBool(),
            CompletedTourId = r.ReadString(64),
            CompletedTourName = r.ReadString(96),
            TourCompletionBonusCash = r.ReadInt64(),
            TourCompletionBonusFans = r.ReadInt64(),
            TourCompletionForgeTokens = r.ReadInt32(),
            UnlockedShopTag = r.ReadString(64),
        };
    }

    public sealed class PeerActivityPacket
    {
        public OnlinePeerActivity Activity;
        public bool IsReady = true;
        public LiveAudioBroadcastFlags LiveAudioBroadcast;

        public void Serialize(NetBufferWriter w)
        {
            w.WriteByte((byte) Activity);
            w.WriteBool(IsReady);
            w.WriteByte((byte) LiveAudioBroadcast);
        }

        public static PeerActivityPacket Deserialize(ref NetBufferReader r) => new()
        {
            Activity = (OnlinePeerActivity) r.ReadByte(),
            IsReady = r.ReadBool(),
            LiveAudioBroadcast = (LiveAudioBroadcastFlags) r.ReadByte(),
        };
    }

    /// <summary>
    /// Phase C opt-in 5 ms ultra-low-latency live Real Guitar or Vocal audio frame over UnreliableFast.
    /// Wire size: 16B header + 124B IMA ADPCM = 140 bytes (or 496 bytes for LAN 16-bit PCM).
    /// </summary>
    public sealed class LiveAudioFramePacket
    {
        public const int MAX_PAYLOAD_BYTES = 480;

        public byte SeatId;
        public LiveAudioStreamKind StreamKind;
        public LiveAudioCodecKind Codec;
        public ushort Sequence;
        public long SongInputTimeSamples;
        public byte Flags; // bit 0: VoiceOrSignalActive
        public byte[] PayloadBytes = Array.Empty<byte>();

        public void Serialize(NetBufferWriter w)
        {
            w.WriteByte(SeatId);
            w.WriteByte((byte) StreamKind);
            w.WriteByte((byte) Codec);
            w.WriteUInt16(Sequence);
            w.WriteInt64(SongInputTimeSamples);
            w.WriteByte(Flags);
            w.WriteByteArray(PayloadBytes, MAX_PAYLOAD_BYTES);
        }

        public static LiveAudioFramePacket Deserialize(ref NetBufferReader r) => new()
        {
            SeatId = r.ReadByte(),
            StreamKind = (LiveAudioStreamKind) r.ReadByte(),
            Codec = (LiveAudioCodecKind) r.ReadByte(),
            Sequence = r.ReadUInt16(),
            SongInputTimeSamples = r.ReadInt64(),
            Flags = r.ReadByte(),
            PayloadBytes = r.ReadByteArray(MAX_PAYLOAD_BYTES),
        };
    }

    public sealed class SongSuggestionPacket
    {
        public int SenderPeerId;
        public string SenderName = string.Empty;
        public HashWrapper SongHash;
        public string SongTitle = string.Empty;
        public string SongArtist = string.Empty;

        public void Serialize(NetBufferWriter w)
        {
            w.WriteInt32(SenderPeerId);
            w.WriteString(SenderName, 64);
            w.WriteHash(SongHash);
            w.WriteString(SongTitle, 128);
            w.WriteString(SongArtist, 128);
        }

        public static SongSuggestionPacket Deserialize(ref NetBufferReader r) => new()
        {
            SenderPeerId = r.ReadInt32(),
            SenderName = r.ReadString(64),
            SongHash = r.ReadHash(),
            SongTitle = r.ReadString(128),
            SongArtist = r.ReadString(128),
        };
    }

    public sealed class DynamicTourSnapshotChunkPacket
    {
        public const int MAX_CHUNK_BYTES = 900; // safely below 1280B Tailscale MTU

        public string TourId = string.Empty;
        public ushort ChunkIndex;
        public ushort TotalChunks;
        public byte[] PayloadBytes = Array.Empty<byte>();

        public void Serialize(NetBufferWriter w)
        {
            w.WriteString(TourId, 64);
            w.WriteUInt16(ChunkIndex);
            w.WriteUInt16(TotalChunks);
            w.WriteByteArray(PayloadBytes, MAX_CHUNK_BYTES);
        }

        public static DynamicTourSnapshotChunkPacket Deserialize(ref NetBufferReader r) => new()
        {
            TourId = r.ReadString(64),
            ChunkIndex = r.ReadUInt16(),
            TotalChunks = r.ReadUInt16(),
            PayloadBytes = r.ReadByteArray(MAX_CHUNK_BYTES),
        };
    }

    public sealed class WagerOptInPacket
    {
        public bool OptInMatchBuyIn;
        public long EscrowedBuyIn;

        public void Serialize(NetBufferWriter w)
        {
            w.WriteBool(OptInMatchBuyIn);
            w.WriteInt64(EscrowedBuyIn);
        }

        public static WagerOptInPacket Deserialize(ref NetBufferReader r) => new()
        {
            OptInMatchBuyIn = r.ReadBool(),
            EscrowedBuyIn = r.ReadInt64(),
        };
    }

    public readonly struct ClockPingPacket
    {
        public readonly uint Sequence;
        public readonly long ClientSendMonoMs;

        public ClockPingPacket(uint sequence, long clientSendMonoMs)
        {
            Sequence = sequence;
            ClientSendMonoMs = clientSendMonoMs;
        }

        public void Serialize(NetBufferWriter w)
        {
            w.WriteUInt32(Sequence);
            w.WriteInt64(ClientSendMonoMs);
        }

        public static ClockPingPacket Deserialize(ref NetBufferReader r) =>
            new(r.ReadUInt32(), r.ReadInt64());
    }

    public readonly struct ClockPongPacket
    {
        public readonly uint Sequence;
        public readonly long ClientSendMonoMs;
        public readonly long HostRecvMonoMs;
        public readonly long HostSendMonoMs;

        public ClockPongPacket(uint sequence, long clientSendMonoMs, long hostRecvMonoMs, long hostSendMonoMs)
        {
            Sequence = sequence;
            ClientSendMonoMs = clientSendMonoMs;
            HostRecvMonoMs = hostRecvMonoMs;
            HostSendMonoMs = hostSendMonoMs;
        }

        public void Serialize(NetBufferWriter w)
        {
            w.WriteUInt32(Sequence);
            w.WriteInt64(ClientSendMonoMs);
            w.WriteInt64(HostRecvMonoMs);
            w.WriteInt64(HostSendMonoMs);
        }

        public static ClockPongPacket Deserialize(ref NetBufferReader r) =>
            new(r.ReadUInt32(), r.ReadInt64(), r.ReadInt64(), r.ReadInt64());
    }

    public sealed class NoticeToastPacket
    {
        public bool IsWarning;
        public string Message = string.Empty;

        public void Serialize(NetBufferWriter w)
        {
            w.WriteBool(IsWarning);
            w.WriteString(Message, 256);
        }

        public static NoticeToastPacket Deserialize(ref NetBufferReader r) => new()
        {
            IsWarning = r.ReadBool(),
            Message = r.ReadString(256),
        };
    }

    public static class OnlinePacketCodec
    {
        public static byte[] Encode(OnlinePacketType type, Action<NetBufferWriter> writePayload)
        {
            var writer = new NetBufferWriter(128);
            writer.WriteByte(OnlineProtocolConstants.PROTOCOL_VERSION);
            writer.WriteByte((byte) type);
            writePayload(writer);
            return writer.ToArray();
        }

        public static bool TryReadHeader(
            ReadOnlySpan<byte> data,
            out byte protocolVersion,
            out OnlinePacketType packetType,
            out NetBufferReader payloadReader)
        {
            if (data.Length < 2)
            {
                protocolVersion = 0;
                packetType = 0;
                payloadReader = default;
                return false;
            }

            protocolVersion = data[0];
            packetType = (OnlinePacketType) data[1];
            payloadReader = new NetBufferReader(data.Slice(2));
            return protocolVersion == OnlineProtocolConstants.PROTOCOL_VERSION;
        }

        public static byte[] EncodeLanBeacon(
            int hostPort,
            string bandName,
            string hostName,
            byte currentPeers,
            byte maxPeers,
            byte eraNumber,
            bool requiresPin)
        {
            var w = new NetBufferWriter(96);
            w.WriteUInt32(OnlineProtocolConstants.LAN_BEACON_MAGIC);
            w.WriteByte(OnlineProtocolConstants.PROTOCOL_VERSION);
            w.WriteUInt16((ushort) hostPort);
            w.WriteString(bandName, 64);
            w.WriteString(hostName, 64);
            w.WriteByte(currentPeers);
            w.WriteByte(maxPeers);
            w.WriteByte(eraNumber);
            w.WriteBool(requiresPin);
            return w.ToArray();
        }

        public static bool TryDecodeLanBeacon(ReadOnlySpan<byte> data, string remoteAddress, out Transport.LanBeaconInfo info)
        {
            info = default;
            if (data.Length < 8)
            {
                return false;
            }

            try
            {
                var r = new NetBufferReader(data);
                if (r.ReadUInt32() != OnlineProtocolConstants.LAN_BEACON_MAGIC) return false;
                if (r.ReadByte() != OnlineProtocolConstants.PROTOCOL_VERSION) return false;
                int port = r.ReadUInt16();
                string band = r.ReadString(64);
                string host = r.ReadString(64);
                byte cur = r.ReadByte();
                byte max = r.ReadByte();
                byte era = r.ReadByte();
                bool reqPin = r.ReadBool();
                info = new Transport.LanBeaconInfo(remoteAddress, port, band, host, cur, max, era, reqPin);
                return true;
            }
            catch
            {
                return false;
            }
        }
    }
}
