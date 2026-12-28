using System;
using System.Buffers.Binary;
using System.IO;
using System.Text;
using YARG.Core.Song;

namespace YARG.Core.Networking.Protocol
{
    /// <summary>
    /// Zero-reflection, little-endian binary writer for FretShift online packets.
    /// </summary>
    public sealed class NetBufferWriter
    {
        private byte[] _buffer;
        private int _position;

        public NetBufferWriter(int initialCapacity = 256)
        {
            _buffer = new byte[Math.Max(64, initialCapacity)];
            _position = 0;
        }

        public int Length => _position;
        public ReadOnlySpan<byte> WrittenSpan => new(_buffer, 0, _position);

        public void Reset() => _position = 0;

        public byte[] ToArray()
        {
            var copy = new byte[_position];
            Buffer.BlockCopy(_buffer, 0, copy, 0, _position);
            return copy;
        }

        private void EnsureCapacity(int additionalBytes)
        {
            int required = _position + additionalBytes;
            if (required <= _buffer.Length)
            {
                return;
            }

            int nextSize = _buffer.Length * 2;
            while (nextSize < required)
            {
                nextSize *= 2;
            }

            Array.Resize(ref _buffer, nextSize);
        }

        public void WriteByte(byte value)
        {
            EnsureCapacity(1);
            _buffer[_position++] = value;
        }

        public void WriteSByte(sbyte value) => WriteByte(unchecked((byte) value));
        public void WriteBool(bool value) => WriteByte(value ? (byte) 1 : (byte) 0);

        public void WriteInt16(short value)
        {
            EnsureCapacity(2);
            BinaryPrimitives.WriteInt16LittleEndian(_buffer.AsSpan(_position, 2), value);
            _position += 2;
        }

        public void WriteUInt16(ushort value)
        {
            EnsureCapacity(2);
            BinaryPrimitives.WriteUInt16LittleEndian(_buffer.AsSpan(_position, 2), value);
            _position += 2;
        }

        public void WriteInt32(int value)
        {
            EnsureCapacity(4);
            BinaryPrimitives.WriteInt32LittleEndian(_buffer.AsSpan(_position, 4), value);
            _position += 4;
        }

        public void WriteUInt32(uint value)
        {
            EnsureCapacity(4);
            BinaryPrimitives.WriteUInt32LittleEndian(_buffer.AsSpan(_position, 4), value);
            _position += 4;
        }

        public void WriteInt64(long value)
        {
            EnsureCapacity(8);
            BinaryPrimitives.WriteInt64LittleEndian(_buffer.AsSpan(_position, 8), value);
            _position += 8;
        }

        public void WriteUInt64(ulong value)
        {
            EnsureCapacity(8);
            BinaryPrimitives.WriteUInt64LittleEndian(_buffer.AsSpan(_position, 8), value);
            _position += 8;
        }

        public void WriteSingle(float value) => WriteInt32(BitConverter.SingleToInt32Bits(value));
        public void WriteDouble(double value) => WriteInt64(BitConverter.DoubleToInt64Bits(value));

        public void WriteGuid(Guid value)
        {
            EnsureCapacity(16);
            byte[] bytes = value.ToByteArray();
            Buffer.BlockCopy(bytes, 0, _buffer, _position, 16);
            _position += 16;
        }

        public void WriteHash(HashWrapper hash)
        {
            EnsureCapacity(HashWrapper.HASH_SIZE_IN_BYTES);
            byte[] bytes = hash.HashBytes;
            Buffer.BlockCopy(bytes, 0, _buffer, _position, HashWrapper.HASH_SIZE_IN_BYTES);
            _position += HashWrapper.HASH_SIZE_IN_BYTES;
        }

        public void WriteString(string? value, int maxUtf8Bytes = 1024)
        {
            if (string.IsNullOrEmpty(value))
            {
                WriteUInt16(0);
                return;
            }

            byte[] utf8 = Encoding.UTF8.GetBytes(value);
            int len = Math.Min(utf8.Length, Math.Min(maxUtf8Bytes, ushort.MaxValue));
            WriteUInt16((ushort) len);
            EnsureCapacity(len);
            Buffer.BlockCopy(utf8, 0, _buffer, _position, len);
            _position += len;
        }

        public void WriteBytes(ReadOnlySpan<byte> bytes)
        {
            EnsureCapacity(bytes.Length);
            bytes.CopyTo(_buffer.AsSpan(_position, bytes.Length));
            _position += bytes.Length;
        }

        public void WriteByteArray(ReadOnlySpan<byte> bytes, int maxBytes = 1024)
        {
            int len = Math.Min(bytes.Length, Math.Min(maxBytes, ushort.MaxValue));
            WriteUInt16((ushort) len);
            if (len > 0)
            {
                WriteBytes(bytes.Slice(0, len));
            }
        }
    }

    /// <summary>
    /// Bounds-checked little-endian binary reader over ReadOnlySpan&lt;byte&gt;.
    /// </summary>
    public ref struct NetBufferReader
    {
        private readonly ReadOnlySpan<byte> _span;
        private int _position;

        public NetBufferReader(ReadOnlySpan<byte> span)
        {
            _span = span;
            _position = 0;
        }

        public int Position => _position;
        public int Remaining => _span.Length - _position;

        private void EnsureAvailable(int count)
        {
            if (count < 0 || _position + count > _span.Length)
            {
                throw new EndOfStreamException($"Packet truncated: needed {count}B at offset {_position}/{_span.Length}.");
            }
        }

        public byte ReadByte()
        {
            EnsureAvailable(1);
            return _span[_position++];
        }

        public sbyte ReadSByte() => unchecked((sbyte) ReadByte());
        public bool ReadBool() => ReadByte() != 0;

        public short ReadInt16()
        {
            EnsureAvailable(2);
            short v = BinaryPrimitives.ReadInt16LittleEndian(_span.Slice(_position, 2));
            _position += 2;
            return v;
        }

        public ushort ReadUInt16()
        {
            EnsureAvailable(2);
            ushort v = BinaryPrimitives.ReadUInt16LittleEndian(_span.Slice(_position, 2));
            _position += 2;
            return v;
        }

        public int ReadInt32()
        {
            EnsureAvailable(4);
            int v = BinaryPrimitives.ReadInt32LittleEndian(_span.Slice(_position, 4));
            _position += 4;
            return v;
        }

        public uint ReadUInt32()
        {
            EnsureAvailable(4);
            uint v = BinaryPrimitives.ReadUInt32LittleEndian(_span.Slice(_position, 4));
            _position += 4;
            return v;
        }

        public long ReadInt64()
        {
            EnsureAvailable(8);
            long v = BinaryPrimitives.ReadInt64LittleEndian(_span.Slice(_position, 8));
            _position += 8;
            return v;
        }

        public ulong ReadUInt64()
        {
            EnsureAvailable(8);
            ulong v = BinaryPrimitives.ReadUInt64LittleEndian(_span.Slice(_position, 8));
            _position += 8;
            return v;
        }

        public float ReadSingle() => BitConverter.Int32BitsToSingle(ReadInt32());
        public double ReadDouble() => BitConverter.Int64BitsToDouble(ReadInt64());

        public Guid ReadGuid()
        {
            EnsureAvailable(16);
            var guid = new Guid(_span.Slice(_position, 16));
            _position += 16;
            return guid;
        }

        public HashWrapper ReadHash()
        {
            EnsureAvailable(HashWrapper.HASH_SIZE_IN_BYTES);
            var hash = HashWrapper.Create(_span.Slice(_position, HashWrapper.HASH_SIZE_IN_BYTES));
            _position += HashWrapper.HASH_SIZE_IN_BYTES;
            return hash;
        }

        public string ReadString(int maxUtf8Bytes = 1024)
        {
            int len = ReadUInt16();
            if (len == 0)
            {
                return string.Empty;
            }

            if (len > maxUtf8Bytes)
            {
                throw new InvalidDataException($"String length {len} exceeded max allowed {maxUtf8Bytes}.");
            }

            EnsureAvailable(len);
            string value = Encoding.UTF8.GetString(_span.Slice(_position, len));
            _position += len;
            return value;
        }

        public byte[] ReadByteArray(int maxBytes = 1024)
        {
            int len = ReadUInt16();
            if (len == 0)
            {
                return Array.Empty<byte>();
            }

            if (len > maxBytes)
            {
                throw new InvalidDataException($"Byte array length {len} exceeded max allowed {maxBytes}.");
            }

            EnsureAvailable(len);
            byte[] data = _span.Slice(_position, len).ToArray();
            _position += len;
            return data;
        }
    }
}
