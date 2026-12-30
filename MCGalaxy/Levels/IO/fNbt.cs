/*Copyright (c) 2012-2015, Matvei "fragmer" Stefarov <me@matvei.org>
  All rights reserved.

Redistribution and use in source and binary forms, with or without
modification, are permitted provided that the following conditions are met:

1. Redistributions of source code must retain the above copyright notice, this
    list of conditions and the following disclaimer.
2. Redistributions in binary form must reproduce the above copyright notice,
    this list of conditions and the following disclaimer in the documentation
    and/or other materials provided with the distribution.
3. Neither the name of fNbt nor the names of its contributors may be used to
    endorse or promote products derived from this software without specific
    prior written permission.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS "AS IS"
AND ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED TO, THE
IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE
ARE DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT HOLDER OR CONTRIBUTORS BE
LIABLE FOR ANY DIRECT, INDIRECT, INCIDENTAL, SPECIAL, EXEMPLARY, OR
CONSEQUENTIAL DAMAGES (INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE
GOODS OR SERVICES; LOSS OF USE, DATA, OR PROFITS; OR BUSINESS INTERRUPTION)
HOWEVER CAUSED AND ON ANY THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT
LIABILITY, OR TORT (INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT
OF THE USE OF THIS SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.*/
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using MCGalaxy;

namespace fNbt {
    /// <summary> A tag containing a single byte. </summary>
    public sealed class NbtByte : NbtTag {
        public override byte TagType { get { return NbtTagType.TAG_BYTE; } }
        public byte Value;

        internal override void ReadTag(NbtBinaryReader reader) {
            Value = reader.ReadByte();
        }
    }

    /// <summary> A tag containing an array of bytes. </summary>
    public sealed class NbtByteArray : NbtTag {
        public override byte TagType { get { return NbtTagType.TAG_BYTE_ARRAY; } }
        public byte[] Value;

        internal override void ReadTag(NbtBinaryReader reader) {
            int length = reader.ReadInt32();
            if (length < 0)
                throw new InvalidDataException("Negative length given in TAG_Byte_Array");

            Value = reader.ReadBytes(length);
            if (Value.Length < length) throw new EndOfStreamException();
        }
    }

    /// <summary> A tag containing a set of other named tags. Order is not guaranteed. </summary>
    public sealed class NbtCompound : NbtTag, IEnumerable<NbtTag> {
        public override byte TagType { get { return NbtTagType.TAG_COMPOUND; } }
        readonly Dictionary<string, NbtTag> tags = new Dictionary<string, NbtTag>();
        
        public override NbtTag this[string tagName] {
            get {
                NbtTag result;
                tags.TryGetValue(tagName, out result);
                return result;
            }
        }

        public bool Contains(string tagName) { return tags.ContainsKey(tagName); }

        internal override void ReadTag(NbtBinaryReader reader) {
            reader.IncreaseDepth();
            while (true) {
                byte nextTag = reader.ReadByte();
                if (nextTag == NbtTagType.TAG_END) break;
                NbtTag newTag = Construct(nextTag);
                
                string name = reader.ReadString();
                newTag.ReadTag(reader);
                tags.Add(name, newTag);
            }
            reader.DecreaseDepth();
        }

        public IEnumerator<NbtTag> GetEnumerator() { return tags.Values.GetEnumerator(); }
        IEnumerator IEnumerable.GetEnumerator() { return tags.Values.GetEnumerator(); }
    }

    public sealed class NbtDouble : NbtTag {
        public override byte TagType { get { return NbtTagType.TAG_DOUBLE; } }
        public double Value;

        internal override void ReadTag(NbtBinaryReader reader) {
            Value = reader.ReadDouble();
        }
    }

    public sealed class NbtFloat : NbtTag {
        public override byte TagType { get { return NbtTagType.TAG_FLOAT; } }
        public float Value;
        
        internal override void ReadTag(NbtBinaryReader reader) {
            Value = reader.ReadSingle();
        }
    }

    /// <summary> A tag containing a single signed 32-bit integer. </summary>
    public sealed class NbtInt : NbtTag {
        public override byte TagType { get { return NbtTagType.TAG_INT; } }
        public int Value;

        internal override void ReadTag(NbtBinaryReader reader) {
            Value = reader.ReadInt32();
        }
    }

    /// <summary> A tag containing an array of signed 32-bit integers. </summary>
    public sealed class NbtIntArray : NbtTag {
        public override byte TagType { get { return NbtTagType.TAG_INT_ARRAY; } }
        public int[] Value;

        internal override void ReadTag(NbtBinaryReader reader) {
            int length = reader.ReadInt32();
            if (length < 0)
                throw new InvalidDataException("Negative length given in TAG_Int_Array");

            Value = new int[length];
            for (int i = 0; i < length; i++)
                Value[i] = reader.ReadInt32();
        }
    }

    /// <summary> A tag containing a list of unnamed tags, all of the same kind. </summary>
    public sealed class NbtList : NbtTag {
        public override byte TagType { get { return NbtTagType.TAG_LIST; } }
        public NbtTag[] Tags;

        internal override void ReadTag(NbtBinaryReader reader) {
            byte type  = reader.ReadByte();
            int length = reader.ReadInt32();
            
            if (length < 0) throw new InvalidDataException("Negative list size given");
            Tags = new NbtTag[length];
            reader.IncreaseDepth();

            for (int i = 0; i < length; i++)
            {
                NbtTag child = NbtTag.Construct(type);
                child.ReadTag(reader);
                Tags[i] = child;
            }
            reader.DecreaseDepth();
        }
    }

    /// <summary> A tag containing a single signed 64-bit integer. </summary>
    public sealed class NbtLong : NbtTag {
        public override byte TagType { get { return NbtTagType.TAG_LONG; } }
        public long Value;

        internal override void ReadTag(NbtBinaryReader reader) {
            Value = reader.ReadInt64();
        }
    }

    /// <summary> A tag containing a single signed 16-bit integer. </summary>
    public sealed class NbtShort : NbtTag {
        public override byte TagType { get { return NbtTagType.TAG_SHORT; } }
        public short Value;

        internal override void ReadTag(NbtBinaryReader reader) {
            Value = reader.ReadInt16();
        }
    }

    /// <summary> A tag containing a single string. String is stored in UTF-8 encoding. </summary>
    public sealed class NbtString : NbtTag {
        public override byte TagType { get { return NbtTagType.TAG_STRING; } }
        public string Value;

        internal override void ReadTag(NbtBinaryReader reader) {
            Value = reader.ReadString();
        }
    }

    /// <summary> Base class for different kinds of named binary tags. </summary>
    public abstract class NbtTag {
        public abstract byte TagType { get; }

        internal abstract void ReadTag(NbtBinaryReader reader);

        public virtual NbtTag this[string tagName] {
            get { throw new InvalidOperationException("String indexers only work on NbtCompound tags."); }
            set { throw new InvalidOperationException("String indexers only work on NbtCompound tags."); }
        }

        public byte ByteValue {
            get {
                if (TagType == NbtTagType.TAG_BYTE) return ((NbtByte)this).Value;
                throw new InvalidCastException("Cannot get ByteValue from " + TagType);
            }
        }
        
        public float FloatValue {
            get {
                if (TagType == NbtTagType.TAG_FLOAT) return ((NbtFloat)this).Value;
                throw new InvalidCastException("Cannot get FloatValue from " + TagType);
            }
        }

        public short ShortValue {
            get {
                switch (TagType) {
                        case NbtTagType.TAG_BYTE: return ((NbtByte)this).Value;
                        case NbtTagType.TAG_SHORT: return ((NbtShort)this).Value;
                    default:
                        throw new InvalidCastException("Cannot get ShortValue from " + TagType);
                }
            }
        }

        public int IntValue {
            get {
                switch (TagType) {
                        case NbtTagType.TAG_BYTE: return ((NbtByte)this).Value;
                        case NbtTagType.TAG_SHORT: return ((NbtShort)this).Value;
                        case NbtTagType.TAG_INT:  return ((NbtInt)this).Value;
                    default:
                        throw new InvalidCastException("Cannot get IntValue from " + TagType);
                }
            }
        }

        public byte[] ByteArrayValue {
            get {
                if (TagType == NbtTagType.TAG_BYTE_ARRAY) return ((NbtByteArray)this).Value;
                throw new InvalidCastException("Cannot get ByteArrayValue from " + TagType);
            }
        }
        
        public string StringValue {
            get {
                if (TagType == NbtTagType.TAG_STRING) return ((NbtString)this).Value;
                throw new InvalidCastException("Cannot get StringValue from " + TagType);
            }
        }
        
        internal static NbtTag Construct(byte type) {
            switch (type) {
                    case NbtTagType.TAG_BYTE: return new NbtByte();
                    case NbtTagType.TAG_SHORT: return new NbtShort();
                    case NbtTagType.TAG_INT: return new NbtInt();
                    case NbtTagType.TAG_LONG: return new NbtLong();
                    case NbtTagType.TAG_FLOAT: return new NbtFloat();
                    case NbtTagType.TAG_DOUBLE: return new NbtDouble();
                    case NbtTagType.TAG_BYTE_ARRAY: return new NbtByteArray();
                    case NbtTagType.TAG_STRING: return new NbtString();
                    case NbtTagType.TAG_LIST: return new NbtList();
                    case NbtTagType.TAG_COMPOUND: return new NbtCompound();
                    case NbtTagType.TAG_INT_ARRAY: return new NbtIntArray();
            }
            throw new InvalidDataException("Unsupported NBT tag type: " + type);
        }
    }

    /// <summary> BinaryReader wrapper that takes care of reading primitives from an NBT stream,
    /// while taking care of endianness, string encoding, and skipping. </summary>
    internal sealed class NbtBinaryReader
    {
        // 64 bytes to avoid allocation for small strings (which is majority of them)
        readonly byte[] buffer = new byte[64];
        readonly Stream input;

        public NbtBinaryReader(Stream input) { this.input = input; }
        
        public byte ReadByte() {
            int value = input.ReadByte();
            if (value == -1) throw new EndOfStreamException();
            
            return (byte)value;
        }

        public short ReadInt16() {
            FillBuffer(buffer, 2);
            return MemUtils.ReadI16_BE(buffer, 0);
        }

        public int ReadInt32() {
            FillBuffer(buffer, 4);
            return MemUtils.ReadI32_BE(buffer, 0);
        }

        public long ReadInt64() {
            FillBuffer(buffer, 8);
            uint hi = (uint)MemUtils.ReadI32_BE(buffer, 0);
            uint lo = (uint)MemUtils.ReadI32_BE(buffer, 4);
            
            ulong raw = ((ulong)hi << 32) | lo;
            return (long)raw;
        }

        public unsafe float ReadSingle() {
            int raw = ReadInt32();
            return *(float*)&raw;
        }

        public unsafe double ReadDouble() {
            long raw = ReadInt64();
            return *(double*)&raw;
        }

        public string ReadString() {
            short length = ReadInt16();
            if (length < 0) {
                throw new InvalidDataException("Negative string length given");
            }
            
            if (length < buffer.Length) {
                FillBuffer(buffer, length);                
                return Encoding.UTF8.GetString(buffer, 0, length);
            } else {
                byte[] data = ReadBytes(length);
                return Encoding.UTF8.GetString(data);
            }
        }
        
        public byte[] ReadBytes(int count) {
            if (count < 0) throw new ArgumentOutOfRangeException();
            
            byte[] array = new byte[count];
            FillBuffer(array, count);
            return array;
        }

        void FillBuffer(byte[] dst, int count) {
            int offset = 0;
            
            while (count > 0) 
            {
                int read = input.Read(dst, offset, count);
                if (read == 0) throw new EndOfStreamException();
                
                offset += read;
                count  -= read;
            }
        }
        
        
        int depth;
        public void IncreaseDepth() {
            depth++;
            if (depth > 32) throw new InvalidDataException("NBT depth too deep");
        }
        
        public void DecreaseDepth() {
            depth--;
        }
    }

    /// <summary> Represents a complete NBT file. </summary>
    public sealed class NbtFile {
        public NbtCompound RootTag;
        public NbtFile() { RootTag = new NbtCompound(); }

        public void LoadFromStream(Stream stream) {
            if (stream == null) throw new ArgumentNullException("stream");

            using (GZipStream decStream = new GZipStream(stream, CompressionMode.Decompress, true)) 
            {
                // Size of buffers that are used to avoid frequent reads from / writes to compressed streams
                BufferedStream buffered = new BufferedStream(decStream, 8*1024);
                
                // Make sure the first byte in this file is the tag for a TAG_Compound
                int header = buffered.ReadByte();
                if (header < 0) throw new EndOfStreamException();
                if (header != (int)NbtTagType.TAG_COMPOUND)
                    throw new InvalidDataException("Given NBT stream does not start with a TAG_Compound");
                
                NbtBinaryReader reader = new NbtBinaryReader(buffered);
                string rootName = reader.ReadString();
                NbtCompound rootCompound = new NbtCompound();
                rootCompound.ReadTag(reader);
                RootTag = rootCompound;
            }
        }
    }

    /// <summary> Enumeration of named binary tag types, and their corresponding codes. </summary>
    public static class NbtTagType
    {
        /// <summary> TAG_End: This unnamed tag serves no purpose but to signify the end of an open TAG_Compound. </summary>
        public const byte TAG_END = 0x00;
        /// <summary> TAG_Byte: A single byte. </summary>
        public const byte TAG_BYTE = 0x01;
        /// <summary> TAG_Short: A single signed 16-bit integer. </summary>
        public const byte TAG_SHORT = 0x02;
        /// <summary> TAG_Int: A single signed 32-bit integer. </summary>
        public const byte TAG_INT = 0x03;
        /// <summary> TAG_Long: A single signed 64-bit integer. </summary>
        public const byte TAG_LONG = 0x04;
        /// <summary> TAG_Float: A single IEEE-754 single-precision floating point number. </summary>
        public const byte TAG_FLOAT = 0x05;
        /// <summary> TAG_Double: A single IEEE-754 double-precision floating point number. </summary>
        public const byte TAG_DOUBLE = 0x06;
        /// <summary> TAG_Byte_Array: A length-prefixed array of bytes. </summary>
        public const byte TAG_BYTE_ARRAY = 0x07;
        /// <summary> TAG_String: A length-prefixed UTF-8 string. </summary>
        public const byte TAG_STRING = 0x08;
        /// <summary> TAG_List: A list of nameless tags, all of the same type. </summary>
        public const byte TAG_LIST = 0x09;
        /// <summary> TAG_Compound: A set of named tags. </summary>
        public const byte TAG_COMPOUND = 0x0a;
        /// <summary> TAG_Int_Array: A length-prefixed array of signed 32-bit integers. </summary>
        public const byte TAG_INT_ARRAY = 0x0b;
    }
}