/*
    Copyright 2015-2026 MCGalaxy
        
    Dual-licensed under the Educational Community License, Version 2.0 and
    the GNU General Public License, Version 3 (the "Licenses"); you may
    not use this file except in compliance with the Licenses. You may
    obtain a copy of the Licenses at
    
    https://opensource.org/license/ecl-2-0/
    https://www.gnu.org/licenses/gpl-3.0.html
    
    Unless required by applicable law or agreed to in writing,
    software distributed under the Licenses are distributed on an "AS IS"
    BASIS, WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express
    or implied. See the Licenses for the specific language governing
    permissions and limitations under the Licenses.
 */
using System;
using System.IO;
using MCGalaxy.Util;
using MCGalaxy.Maths;
using EntryAction       = MCGalaxy.DB.BlockDBFile.EntryAction;
using EntryActionReturn = MCGalaxy.DB.BlockDBFile.EntryActionReturn;
using ReadFilter        = MCGalaxy.DB.BlockDBFile.ReadFilter;
using FilterType        = MCGalaxy.DB.BlockDBFile.ReadFilter.FilterType;

namespace MCGalaxy.DB 
{
    public unsafe sealed class BlockDBFile_V2 : BlockDBFile 
    {
        public override ushort Version { get { return 2; } }
        public override int HeaderSize { get { return 4096; } }

        public const int EntrySize       = 16;
        public new const int BulkEntries = 4096;

        public const int HeaderIndexCount = 16; // 8 bytes

        /*
        This is how the compressed .cbdb file works for Version 2:

        First of all, V2 reworked entry flags, so that BlockDBFlags.ManualPlace - BlockDBFlags.FixGrass, which used to be a 12 bit field
            are now just a simple 0-11 range since they're mutually exclusive.

        Every chunk is a 4096 byte block that holds the entries.
        The file header is also a 4096 byte block, but it does not contain entries. It does contain the entry count of the file though.
        Each chunk also has a header, detailing its compression bitmap and compressed values. It looks like this:
        [Chunk] = [Chunk Header][Uncompressed (or only a little bit compressed) Data]
        The reason for chunks to be in 4096 byte blocks, aligned by multipled of 4096, is due to pagefile optimizations to reduce syscalls.
        Each chunk may hold an unbounded amount of entries, although due to MCGalaxy's limitations, it cannot be bigger than the world size, so ~134M entries.
        
        To add new entries to a file, we look at the last chunk, which is easy because each 4096 byte block is a chunk.
        Then, entry by entry, we check what will happen to the chunk's full byte size if we were to add that entry.
        If it goes beyond 4096, then we don't add the entry.
        Instead, we write down the chunk to the stream and then move to the next chunk and continue adding entries there.
        This allows for little space to be wasted in the file.
        
        The file header byte position is structured like so:
        0-7:   "CBDB_MCG"   - String identifier
        8-9:   Version      - ushort
        10-11: Dims.X       - The dimensions of the map for determining the index - ushort
        12-13: Dims.Y       - ushort
        14-15: Dims.Z       - ushort
        16-23: Count        - The total amount of entries in the file - long

        The chunk header byte position is structured like so:
        0:   Comp           - The bit flags of the compression applied in the chunk's entries - ushort
        2-6: Count          - How many entries have been compressed under this header - int
        --- Compressed values (in order) ---
        PlayerID            - The ID of the player who did something to a certain block - int
        Time                - The time it happened, in seconds (Overflow will happen in a few decades) - int
        Index               - The packed position of the blocks. It works a bit differently when compressed - int
        IndexDelta          - The rate of change in the index - int 
        OldRaw              - The ID of the previous block - byte
        NewRaw              - The ID of the new block - byte
        Flags               - Special flags for the action - ushort

        The compression bit flags work like so:
        - "Compressed everything" means this field is not present within the entries, but instead is in the chunk header because the value is equal in all entries.
        - The levels are in ascending order of importance. Level 2 compression is better than compression 1. Or, at the very least, it's not worse.
        PlayerID:
            3 - Compresses everything.                              (4 bytes in header) (0 bytes per entry)                        
            2 - The values are bytes instead of int.                (0 bytes in header) (1 byte  per entry)
            1 - The values are ushort instead of int.               (0 bytes in header) (2 bytes per entry)
            0 - No compression.                                     (0 bytes in header) (4 bytes per entry)
        Time:
            3 - Compresses everything.                              (4 bytes in header) (0 bytes per entry)
            2 - The per-entry differences (deltas) are bytes.       (4 bytes in header) (1 byte  per entry) [1]
            1 - The per-entry differences (deltas) are ushorts.     (4 bytes in header) (2 bytes per entry)
            0 - No compression.                                     (0 bytes in header) (4 bytes per entry)
        Index:
            7 - Compresses everything.                              (4 bytes in header) (0 bytes per entry) [2]
            6 - The per-entry differences (deltas) are the same.    (8 bytes in header) (0 bytes per entry)
            5 - The per-entry differences (deltas) are sbytes.      (4 bytes in header) (1 byte  per entry)
            4 - The per-entry differences (deltas) are shorts.      (4 bytes in header) (2 bytes per entry)
            3 - The blocks are in a 64x32x32 chunk in the world.    (2 bytes in header) (2 bytes per entry) [3]
            2 - The blocks are in a 32x64x32 chunk in the world.    (2 bytes in header) (2 bytes per entry)
            1 - The blocks are in a 32x32x64 chunk in the world.    (2 bytes in header) (2 bytes per entry)
            0 - No compression.                                     (0 bytes in header) (4 bytes per entry)
        OldRaw:
            1 - Compresses everything.                              (1 byte  in header) (0 bytes per entry)
            0 - No compression.                                     (0 bytes in header) (1 byte  per entry)
        NewRaw:
            1 - Compresses everything.                              (1 byte  in header) (0 bytes per entry)
            0 - No compression.                                     (0 bytes in header) (1 byte  per entry)
        Flags:
            3 - Compresses everything.                              (4 bytes in header) (0 bytes per entry)                        
            2 - The values are bytes instead of ushort.             (0 bytes in header) (1 byte  per entry)
            1 - Not implemented.                                                                            [4]
            0 - No compression.                                     (0 bytes in header) (2 bytes per entry)
        
        [1] There's a way to make this crash V2, but it cannot be done unintentionally, and the server owner has to willingly perform this.
            The server owner opens up the server in MCGalaxy 1.8.8.4 or older, before BlockDB V1 was introduced, and has some changes to
            BlockDB. The server owner then updates the server to a more recent version and does /Server upgradeblockdb. This will prepend
            the SQL database in the new file, if it exists, or just create it. Then, the server owner keeps that .cbdb but reverts the server
            back to 1.8.8.4 or earlier, and then does some more block changes to affect the block DB. Afterwards, the server owner updates
            MCGalaxy again, and runs again /Server upgradeblockdb while the aforementioned .cbdb is still there. After prepending, what
            will happen is that the prepend was assumed to be older changes, but they were newer changes, and thus the per-entry difference
            becomes negative, but V2 willingly does not support negative time delta for better compressability. I consider this bug to be
            irrelevant to be fixed or paid attention to, as it can only be done by the server owner and with the full intention to do so.
            Edit: I could be wrong but if the delta is negative, I think it might just go to level 0, so it won't crash at all.
        
        [2] This one is basically impossible to happen naturally. It's difficult to even do it intentionally. I don't really know what to use
            this compression for. I couldn't find any useful compression that could be used for one of the levels, so I kept this here, even
            if it will never happen realistically.

        [3] Even though levels 1-3 technically use less space than level 4, I prefer to keep it organized like this. A 2 byte difference in
            the header is not realistically noticeable.
        
        [4] I don't really know what to implement here either tbh. An idea could be to bring two of each OldRaw and NewRaw bits to keep it
            within a byte, so if NewRaw is always within a 1024 block range, say 2048-3071 and OldRaw is always within a 1024 block range,
            say 1024-2047, then compression level 1 would apply here. The thing is that this would render level 2 useless since this would
            also cover that one. Considering how index compression level 1-3 reduced only about like 5% of file size compared to not having
            it while all other compressions are active, I think I'll pass on this effort.
        */

        public override void WriteEntries(Stream s, Vec3U16 dims, FastList<BlockDBEntry> entries) {
            byte[] entriesCountArray = new byte[sizeof(long)];
            byte[] lastChunk = new byte[BlockSize];

            FastList<BlockDBEntry> compEntries = new FastList<BlockDBEntry>(BulkEntries+1);

            // Getting the count from the header to update it
            // Slow, but provides a quick read for CountEntries
            s.Position = HeaderIndexCount;
            StreamUtils.ReadFully(s, entriesCountArray, 0, sizeof(long));
            long count = ReadInt64(entriesCountArray, 0);
            // Prevents count from reading garbage on a new file
            if (s.Length <= BlockSize) count = 0;
            
            SetStreamToLastBlock(s);

            if (s.Length - s.Position >= BlockSize) {
                long pos = s.Position;
                StreamUtils.ReadFully(s, lastChunk, 0, BlockSize);
                s.Position = pos;
            }

            CompressedChunkV2 compChunk = new CompressedChunkV2(dims, lastChunk, compEntries);

            for (int i = 0; i < entries.Count; i++) {
                compChunk.TryAddEntry(entries.Items[i]);

                if (compChunk.IsFull) {
                    compChunk.Compress();
                    s.Write(compChunk.Bulk, 0, BlockSize);
                    compChunk.Clear();
                    compChunk.TryAddEntry(entries.Items[i]);
                    continue;
                }
            }
            count += entries.Count;

            // Nodes ran out of entries before compChunk could get full
            if (compChunk.Count > 0 && !compChunk.IsFull) {
                compChunk.Compress();
                s.Write(compChunk.Bulk, 0, BlockSize);
            }

            // Updating the count at the header
            s.Position = HeaderIndexCount;
            WriteInt64(count, entriesCountArray, 0);
            s.Write(entriesCountArray, 0, sizeof(long));
        }

        // The code for this function might look similar to the one above, but it is faster to
        // write this all out than to keep calling the function above
        public override void WriteEntries(Stream s, Vec3U16 dims, BlockDBCache cache) {
            //byte[] bulk = new byte[ChunkMaxByteSize];

            byte[] entriesCountArray = new byte[sizeof(long)];
            byte[] lastChunk = new byte[BlockSize];
            FastList<BlockDBEntry> entries = new FastList<BlockDBEntry>(BulkEntries+1);
            BlockDBCacheNode node = cache.Tail;
            
            // Getting the count from the header to update it
            s.Position = HeaderIndexCount;
            StreamUtils.ReadFully(s, entriesCountArray, 0, sizeof(long));
            long count = ReadInt64(entriesCountArray, 0);
            // Prevents count from reading garbage on a new file
            if (s.Length <= BlockSize) count = 0;

            SetStreamToLastBlock(s);

            if (s.Length - s.Position >= BlockSize) {
                long pos = s.Position;
                StreamUtils.ReadFully(s, lastChunk, 0, BlockSize);
                s.Position = pos;
            }

            CompressedChunkV2 compChunk = new CompressedChunkV2(dims, lastChunk, entries);

            while (node != null) {
                for (int i = 0; i < node.Count; i++) {
                    BlockDBEntry entry = node.Unpack(node.Entries[i]);

                    // The entry will not get added if its addition makes the chunk over 4096 bytes long and IsFull will become true instead
                    compChunk.TryAddEntry(entry);

                    if (compChunk.IsFull) {
                        compChunk.Compress();
                        s.Write(compChunk.Bulk, 0, BlockSize);
                        compChunk.Clear();
                        compChunk.TryAddEntry(entry);
                        continue;
                    }
                }

                count += node.Count;
                lock (cache.Locker)
                    node = node.Next;
            }

            // Nodes ran out of entries before compChunk could get full
            if (compChunk.Count > 0 && !compChunk.IsFull) {
                compChunk.Compress();
                s.Write(compChunk.Bulk, 0, BlockSize);
            }

            // Updating the count at the header
            s.Position = HeaderIndexCount;
            WriteInt64(count, entriesCountArray, 0);
            s.Write(entriesCountArray, 0, sizeof(long));
            
        }

        public override long CountEntries(Stream s) {
            if (s.Length <= BlockSize) return 0;

            byte[] entriesCountArray = new byte[sizeof(long)];
            s.Position = HeaderIndexCount;
            StreamUtils.ReadFully(s, entriesCountArray, 0, sizeof(long));
            
            return ReadInt64(entriesCountArray, 0);
        }

        /// <summary> Resizes the Block DB file by decompressing it all, changing the values, and compressing it again. </summary>
        // This looks slow.
        public override void ResizeFile(Stream src, Stream dst, BlockDB db, Vec3U16 dims) {
            if (src.Length <= BlockSize) return;
            
            src.Position = HeaderSize;
            dst.Position = HeaderSize;

            byte[] srcCompBulk = new byte[BlockSize];
            byte[] dstCompBulk = new byte[BlockSize];
            FastList<BlockDBEntry> srcEntries = new FastList<BlockDBEntry>(BulkEntries+1);
            FastList<BlockDBEntry> dstEntries = new FastList<BlockDBEntry>(BulkEntries+1);

            CompressedChunkV2 dstCompChunk = new CompressedChunkV2(db.Dims, dstCompBulk, dstEntries);

            int x, y, z;
            long count = 0;
            while (src.Length - src.Position >= BlockSize) {
                StreamUtils.ReadFully(src, srcCompBulk, 0, BlockSize);
                CompressedChunkV2 srcCompChunk = new CompressedChunkV2(dims, srcCompBulk, srcEntries);
                srcCompChunk.DecompressEntries();
                count += srcCompChunk.Count;

                if (srcEntries.Count == srcCompChunk.Count) {
                    for (int i = 0; i < srcCompChunk.Count; i++) {
                        PosFromIndex(dims, srcEntries.Items[i].Index, out x, out y, out z);
                        srcEntries.Items[i].Index = IndexFromPos(db.Dims, x, y, z);

                        dstCompChunk.TryAddEntry(srcEntries.Items[i]);

                        if (dstCompChunk.IsFull) {
                            dstCompChunk.Compress();
                            dst.Write(dstCompChunk.Bulk, 0, BlockSize);
                            dstCompChunk.Clear();
                            dstCompChunk.TryAddEntry(srcEntries.Items[i]);
                            continue;
                        }
                    }
                } else {
                    for (int i = 0; i < srcCompChunk.Count; i++) {
                        BlockDBEntry entry = srcEntries.Items[0];
                        PosFromIndex(dims, entry.Index + i * srcCompChunk.IndexDeltaArray[0], out x, out y, out z);
                        entry.Index = IndexFromPos(db.Dims, x, y, z);

                        dstCompChunk.TryAddEntry(entry);

                        if (dstCompChunk.IsFull) {
                            dstCompChunk.Compress();
                            dst.Write(dstCompChunk.Bulk, 0, BlockSize);
                            dstCompChunk.Clear();
                            dstCompChunk.TryAddEntry(entry);
                            continue;
                        }
                    }
                }
            }

            if (dstCompChunk.Count > 0 && !dstCompChunk.IsFull) {
                dstCompChunk.Compress();
                dst.Write(dstCompChunk.Bulk, 0, BlockSize);
            }

            byte[] entriesCountArray = new byte[sizeof(long)];
            dst.Position = HeaderIndexCount;
            WriteInt64(count, entriesCountArray, 0);
            dst.Write(entriesCountArray, 0, sizeof(long));
        }

        public override void ReadForward(Stream s, Vec3U16 dims, ReadFilter filter, EntryAction TryOutput) {
            if (s.Length <= BlockSize) return;

            s.Position = HeaderSize;

            byte[] bulk     = new byte[BulkEntries * EntrySize];
            byte[] compBulk = new byte[BlockSize];
            fixed (byte* ptr = bulk) {
                while (s.Length - s.Position >= BlockSize) {
                    BlockDBEntry* entryPtr = (BlockDBEntry*) ptr;

                    StreamUtils.ReadFully(s, compBulk, 0, BlockSize);

                    CompressedChunkV2 compChunk = new CompressedChunkV2(dims, compBulk);
                    int count = compChunk.DecompressEntries(entryPtr, filter, TryOutput);
                    if (count == 0) continue;

                    for (int i = 0; i < count; i++) {
                        TryOutput(*entryPtr);
                        entryPtr++;
                    }
                }
            }
            
        }
        
        public override void ReadBackward(Stream s, Vec3U16 dims, ReadFilter filter, EntryAction TryOutput) {
            if (s.Length <= BlockSize) return;
            
            SetStreamToLastBlock(s);
            if (s.Length - s.Position < BlockSize) return; // Only one chunk and it's corrupted

            byte[] bulk     = new byte[BulkEntries * EntrySize];
            byte[] compBulk = new byte[BlockSize];
            fixed (byte* ptr = bulk) {
                while (s.Position >= BlockSize) {
                    BlockDBEntry* entryPtr = (BlockDBEntry*) ptr;

                    long posNext = s.Position - BlockSize;
                    StreamUtils.ReadFully(s, compBulk, 0, BlockSize);
                    s.Position = posNext;

                    CompressedChunkV2 compChunk = new CompressedChunkV2(dims, compBulk);
                    int count = compChunk.DecompressEntries(entryPtr, filter, TryOutput);
                    if (count == 0) continue;

                    entryPtr += (count - 1);
                    for (int i = count-1; i >= 0; i--) {
                        if (TryOutput(*entryPtr) == EntryActionReturn.TimeBeforeStart) return;
                        entryPtr--;
                    }
                }
            }
        }

        void SetStreamToLastBlock(Stream s) {
            // This truncates the lower 12 bits off - so e.g. if a power off occurred
            // and 5732 bytes were in the file, this sets the position to byte 4096
            // The bytes after 4096 are then treated as garbage. Either ignored or overwritten
            s.Position = s.Length & ~0xFFF;

            // Also make sure it's not the file header
            if (s.Position <= BlockSize) {
                s.Position = BlockSize;
            } else {
                // s.Length is always a multiple of 4096 bytes so this subtraction is necessary to go to the last block
                s.Position -= BlockSize;
                if (s.Position < BlockSize)
                    s.Position = BlockSize;
            }
        }
    }

    class CompressedChunkV2 {
        // Sizes
        public const int ChunkHeaderMinSize     = 2 + // Compression level (ushort)
                                                  4;  // Count of how many entries compressed (int)
        public const int ChunkHeaderNecessaryForFullCompression = 4 + // Player ID (int)
                                                                  4 + // Time it happened (int)
                                                                  4 + // Index to find the block position in the world (int)
                                                                  1 + // OldRaw (byte)
                                                                  1 + // NewRaw (byte)
                                                                  2;  // Block flags (ushort)

        public const int BlockSize              = 4096;
        public const int BulkCompEntries        = BlockSize - ChunkHeaderMinSize - ChunkHeaderNecessaryForFullCompression + 4; // Maximum count for a non-fully compressed chunk

        // Masks
        public const ushort PlayerIDMask        = 0x0003; // 0000 0000 0000 0011
        public const byte   PlayerIDMaskShift   = 0;
        public const ushort TimeMask            = 0x000C; // 0000 0000 0000 1100
        public const byte   TimeMaskShift       = 2;
        public const ushort IndexMask           = 0x0070; // 0000 0000 0111 0000
        public const byte   IndexMaskShift      = 4;
        public const ushort OldRawMask          = 0x0080; // 0000 0000 1000 0000
        public const ushort NewRawMask          = 0x0100; // 0000 0001 0000 0000
        public const ushort FlagsMask           = 0x0600; // 0000 0110 0000 0000
        public const byte   FlagsMaskShift      = 9;
        public const ushort FlagsFullComp       = 0x07FF; // 0000 0111 1111 1111
        public Vec3U16[] ChunkDims = new Vec3U16[]{
            new Vec3U16(64, 32, 32),
            new Vec3U16(32, 64, 32),
            new Vec3U16(32, 32, 64),
        };

        // Main compressed array
        public Vec3U16 Dims;
        public byte[] Bulk = new byte[BlockSize];
        public bool IsFull;

        // Array properties
        public int HeaderByteSize;
        public int EntryByteSize;

        // Header values
        public ushort Comp;
        public int Count;
        public int PlayerID;
        public int Time;
        public int Index;
        public byte OldRaw;
        public byte NewRaw;
        public ushort Flags;

        // Entry value offsets
        public int EntryOffsetPlayerID;
        public int EntryOffsetTime;
        public int EntryOffsetIndex;
        public int EntryOffsetOldRaw;
        public int EntryOffsetNewRaw;
        public int EntryOffsetFlags;

        // Time compression
        public int TimeSmallest;
        public int TimeBiggest;
        public int[] TimeDeltaArray = new int[BulkCompEntries-1];
        
        // Index compression
        public int IndexSmallest;
        public int IndexBiggest;
        public int[] IndexDeltaArray = new int[BulkCompEntries-1];
        public bool[] IndexHasComp1to3 = new bool[3];
        public Vec3U16[] IndexChunkPos = new Vec3U16[3]; // Keeps track of the chunk positions of the first entry

        public FastList<BlockDBEntry> EntriesDecompressed;

        // Getters
        /*
        public long ByteSize {
            get { return HeaderByteSize + Count * EntryByteSize; }
        }
        */

        public CompressedChunkV2(Vec3U16 dims, byte[] bulk){
            Dims = dims;
            Bulk = bulk;
            IsFull = false;

            int idx = 0;
            Comp = ReadU16(Bulk, idx); idx += 2;
            Count = ReadInt32(Bulk, idx); idx += 4;

            IndexHasComp1to3[0] = true;
            IndexHasComp1to3[1] = true;
            IndexHasComp1to3[2] = true;

            if (Count == 0) {
                Comp = FlagsFullComp;
                Count = 0;

                PlayerID = 0;
                Time = 0;
                Index = 0;
                OldRaw = 0;
                NewRaw = 0;
                Flags = 0;
                
                TimeSmallest = 0;
                TimeBiggest = 0;

                IndexSmallest = 0;
                IndexBiggest = 0;

                HeaderByteSize = 0;
                EntryByteSizeSet();
                return;
            }
            
            if ((Comp & PlayerIDMask) >> PlayerIDMaskShift == 3) {
                PlayerID = ReadInt32(Bulk, idx); idx += 4;
            } else {
                PlayerID = 0;
            }

            if ((Comp & TimeMask) >> TimeMaskShift != 0) {
                Time = ReadInt32(Bulk, idx); idx += 4;
                TimeSmallest = Time;
                TimeBiggest = Time;
            } else {
                Time = 0;
            }

            int chunkIndex = 0;
            switch((Comp & IndexMask) >> IndexMaskShift) {
                // Everything compressed
                case 7:
                    Index = ReadInt32(Bulk, idx); idx += 4;
                    IndexSmallest = Index;
                    IndexBiggest = Index;
                    IndexChunkPos[0] = GetChunkPosFromBlock(ChunkDims[0], Index);
                    IndexChunkPos[1] = GetChunkPosFromBlock(ChunkDims[1], Index);
                    IndexChunkPos[2] = GetChunkPosFromBlock(ChunkDims[2], Index);
                    break;
                // Delta compressed
                case 6:
                    Index = ReadInt32(Bulk, idx); idx += 4;
                    IndexDeltaArray[0] = ReadInt32(Bulk, idx); idx += 4;
                    if (IndexDeltaArray[0] >= 0) {
                        IndexSmallest = Index;
                        IndexBiggest = Index + (Count-1) * IndexDeltaArray[0];
                    } else {
                        IndexSmallest = Index + (Count-1) * IndexDeltaArray[0];
                        IndexBiggest = Index;
                    }
                    break;
                // Delta is at most a signed byte
                case 5:
                    Index = ReadInt32(Bulk, idx); idx += 4;
                    // We'll do IndexDeltaArray, IndexSmallest, and IndexBiggest later
                    break;
                // Delta is at most a short
                case 4:
                    Index = ReadInt32(Bulk, idx); idx += 4;
                    // We'll do IndexDeltaArray, IndexSmallest, and IndexBiggest later
                    break;
                case 3:
                    chunkIndex = ReadU16(Bulk, idx); idx += 2;
                    break;
                case 2:
                    chunkIndex = ReadU16(Bulk, idx); idx += 2;
                    break;
                case 1:
                    chunkIndex = ReadU16(Bulk, idx); idx += 2;
                    break;
                // No compression
                default:
                    // Still gonna find Index, IndexSmallest, and IndexBiggest though
                    Index = 0;
                    break;
            }

            if ((Comp & OldRawMask) != 0) {
                OldRaw = Bulk[idx++];
            } else {
                OldRaw = 0;
            }

            if ((Comp & NewRawMask) != 0) {
                NewRaw = Bulk[idx++];
            } else {
                NewRaw = 0;
            }

            if((Comp & FlagsMask) >> FlagsMaskShift == 3) {
                Flags = ReadU16(Bulk, idx); idx += 2;
            } else {
                Flags = 0;
            }

            HeaderByteSize = idx;
            EntryByteSizeSet();

            // Time to get TimeDeltaArray, TimeSmallest, and TimeBiggest
            if ((Comp & TimeMask) >> TimeMaskShift == 0) {
                int time = 0;
                int timePrevious = 0;
                for (int i = 0; i < Count; i++) {
                    int bulkIndex = HeaderByteSize + i * EntryByteSize + EntryOffsetTime;
                    time = ReadInt32(Bulk, bulkIndex);

                    if (i == 0) {
                        Time = time;
                        TimeSmallest = time;
                        TimeBiggest = time;
                    } else {
                        TimeDeltaArray[i-1] = time - timePrevious;
                    }

                    if (time < TimeSmallest) {
                        TimeSmallest = time;
                    }
                    if (time > TimeBiggest) {
                        TimeBiggest = time;
                    }

                    timePrevious = time;
                }
            } else if ((Comp & TimeMask) >> TimeMaskShift <= 2) {
                int time = Time;
                int timePrevious = 0;
                TimeSmallest = time;
                TimeBiggest = time;
                for (int i = 0; i < Count; i++) {
                    int bulkIndex = HeaderByteSize + i * EntryByteSize + EntryOffsetTime;
                    
                    int delta;
                    if ((Comp & TimeMask) >> TimeMaskShift == 2) {
                        delta = Bulk[bulkIndex];
                    } else {
                        delta = ReadU16(Bulk, bulkIndex);
                    }

                    if (i+1 < Count) {
                        TimeDeltaArray[i] = delta;
                    }

                    time += delta;
                    TimeBiggest += delta;
                    timePrevious = time;
                }
            }
            
            // Time to get IndexDeltaArray, IndexSmallest, IndexBiggest, and the block chunk positions
            if ((Comp & IndexMask) >> IndexMaskShift == 0) {
                int index = 0;
                int indexPrevious = 0;
                for (int i = 0; i < Count; i++) {
                    int bulkIndex = HeaderByteSize + i * EntryByteSize + EntryOffsetIndex;
                    index = ReadInt32(Bulk, bulkIndex);
                    if (i == 0) {
                        Index = index;
                        IndexSmallest = index;
                        IndexBiggest = index;

                        IndexChunkPos[0] = GetChunkPosFromBlock(ChunkDims[0], index);
                        IndexChunkPos[1] = GetChunkPosFromBlock(ChunkDims[1], index);
                        IndexChunkPos[2] = GetChunkPosFromBlock(ChunkDims[2], index);
                    } else {
                        IndexDeltaArray[i-1] = index - indexPrevious;
                    }

                    if (index < IndexSmallest) {
                        IndexSmallest = index;
                    }
                    if (index > IndexBiggest) {
                        IndexBiggest = index;
                    }

                    indexPrevious = index;
                }
            } else if ((Comp & IndexMask) >> IndexMaskShift <= 3) {
                int whichChunk = (Comp & IndexMask) >> IndexMaskShift;
                whichChunk = 3 - whichChunk; // Getting the index for ChunkDims
                int relativeIndex = ReadU16(Bulk, HeaderByteSize + EntryOffsetIndex);

                Vec3U16 chunkPos = GetChunkPos(ChunkDims[whichChunk], chunkIndex);
                int x, y, z;
                BlockDBFile.PosFromIndex(ChunkDims[whichChunk], relativeIndex, out x, out y, out z);
                int index = BlockDBFile.IndexFromPos(Dims,
                    chunkPos.X * ChunkDims[whichChunk].X + x,
                    chunkPos.Y * ChunkDims[whichChunk].Y + y,
                    chunkPos.Z * ChunkDims[whichChunk].Z + z
                );
                int indexPrevious = 0;

                IndexChunkPos[0] = GetChunkPosFromBlock(ChunkDims[0], index);
                IndexChunkPos[1] = GetChunkPosFromBlock(ChunkDims[1], index);
                IndexChunkPos[2] = GetChunkPosFromBlock(ChunkDims[2], index);

                for (int i = 0; i < Count; i++) {
                    int bulkIndex = HeaderByteSize + i * EntryByteSize + EntryOffsetIndex;
                    index = ReadU16(Bulk, bulkIndex);
                    index = GetBlockWorldIndex(whichChunk, (ushort) index);

                    if (i == 0) {
                        Index = index;
                        IndexSmallest = index;
                        IndexBiggest = index;
                    } else {
                        IndexDeltaArray[i-1] = index - indexPrevious;
                    }

                    if (index < IndexSmallest) {
                        IndexSmallest = index;
                    }
                    if (index > IndexBiggest) {
                        IndexBiggest = index;
                    }

                    UpdateChunkBooleans(index);
                    indexPrevious = index;
                }
            } else if ((Comp & IndexMask) >> IndexMaskShift <= 5) {
                int index = Index;
                int indexPrevious = 0;
                IndexSmallest = index;
                IndexBiggest = index;

                IndexChunkPos[0] = GetChunkPosFromBlock(ChunkDims[0], index);
                IndexChunkPos[1] = GetChunkPosFromBlock(ChunkDims[1], index);
                IndexChunkPos[2] = GetChunkPosFromBlock(ChunkDims[2], index);
                for (int i = 0; i < Count; i++) {
                    int bulkIndex = HeaderByteSize + i * EntryByteSize + EntryOffsetIndex;

                    int delta;
                    if ((Comp & IndexMask) >> IndexMaskShift == 5) {
                        delta = (sbyte) Bulk[bulkIndex];
                    } else {
                        delta = ReadInt16(Bulk, bulkIndex);
                    }

                    if (i+1 < Count) {
                        IndexDeltaArray[i] = delta;
                    }

                    index += delta;
                    if (index < IndexSmallest) {
                        IndexSmallest = index;
                    }
                    if (index > IndexBiggest) {
                        IndexBiggest = index;
                    }

                    UpdateChunkBooleans(index);
                    indexPrevious = index;
                }
            } else if ((Comp & IndexMask) >> IndexMaskShift == 6) {
                if (Count < BulkCompEntries) {
                    IndexChunkPos[0] = GetChunkPosFromBlock(ChunkDims[0], Index);
                    IndexChunkPos[1] = GetChunkPosFromBlock(ChunkDims[1], Index);
                    IndexChunkPos[2] = GetChunkPosFromBlock(ChunkDims[2], Index);
                    for (int i = 1; i < Count-1; i++) {
                        IndexDeltaArray[i] = IndexDeltaArray[0];
                        UpdateChunkBooleans(Index + i * IndexDeltaArray[0]);
                    }
                    UpdateChunkBooleans(Index + (Count - 1) * IndexDeltaArray[0]);
                }
            }
        }

        public CompressedChunkV2(Vec3U16 dims, byte[] bulk, FastList<BlockDBEntry> entries) : this(dims, bulk){
            EntriesDecompressed = entries;
            DecompressEntries();
        }

        public void Clear() {
            IsFull = false;

            Comp = FlagsFullComp;
            Count = 0;

            HeaderByteSize = ChunkHeaderMinSize;
            EntryByteSize = 0;

            Array.Clear(Bulk, 0, Bulk.Length);
            TimeDeltaArray[0] = 0;
            IndexDeltaArray[0] = 0;
            EntriesDecompressed.Clear();

            IndexHasComp1to3[0] = true;
            IndexHasComp1to3[1] = true;
            IndexHasComp1to3[2] = true;
        }

        public void TryAddEntry(BlockDBEntry entry) {
            // Setting up with the first value in case the class is empty
            if (Count == 0) {
                EntriesDecompressed.Add(entry);
                Count = 1;
                PlayerID = entry.PlayerID;
                Time = entry.TimeDelta;
                Index = entry.Index;
                OldRaw = entry.OldRaw;
                NewRaw = entry.NewRaw;
                Flags = entry.Flags;

                TimeSmallest = Time;
                TimeBiggest = Time;

                IndexSmallest = Index;
                IndexBiggest = Index;

                IndexChunkPos[0] = GetChunkPosFromBlock(ChunkDims[0], entry.Index);
                IndexChunkPos[1] = GetChunkPosFromBlock(ChunkDims[1], entry.Index);
                IndexChunkPos[2] = GetChunkPosFromBlock(ChunkDims[2], entry.Index);
                return;
            }

            // Quick check to see if no compression has been lost (for EntryByteSize == 0)
            // Count needs to be bigger than 1 because of the delta
            if (EntryByteSize == 0 && Count > 1 &&
                entry.TimeDelta == Time && // Time and Index are checked first because they are the most difficult ones to be equal naturally
                entry.Index == Index + Count * IndexDeltaArray[0] && // This works at level 7 because at level 7 we have IndexDeltaArray[0] = 0
                entry.PlayerID == PlayerID &&
                entry.OldRaw == OldRaw &&
                entry.NewRaw == NewRaw &&
                entry.Flags == Flags
            ) {
                if (entry.Index < IndexSmallest) IndexSmallest = entry.Index;
                if (entry.Index > IndexBiggest) IndexBiggest = entry.Index;

                // Seeing if the new block makes the entires not be in the same chunk
                if ((Comp & IndexMask) >> IndexMaskShift == 6) {
                    UpdateChunkBooleans(entry.Index);
                }

                if (Count < BulkCompEntries) {
                    EntriesDecompressed.Add(entry);
                    IndexDeltaArray[Count-1] = IndexDeltaArray[0];
                    TimeDeltaArray[Count-1]  = TimeDeltaArray[0];
                }

                Count++;
                return;
            }          

            // We're now gonna check for how much compression can be done by reducing the compression level when its conditions are not met
            // If nothing can be compressed already, we can already skip all the checks
            ushort comp = Comp;
            bool IndexHasComp1 = IndexHasComp1to3[0];
            bool IndexHasComp2 = IndexHasComp1to3[1];
            bool IndexHasComp3 = IndexHasComp1to3[2];
            if ((comp & FlagsFullComp) != 0) {
                // Getting the previous entry for delta calculations
                BlockDBEntry entryPrevious;
                if (EntryByteSize > 0) {
                    entryPrevious = EntriesDecompressed.Items[Count - 1];
                } else {
                    entryPrevious = EntriesDecompressed.Items[0];
                }


                // -------------------------------------
                //               PlayerID
                // -------------------------------------
                int compPlayerIDBeginning = (comp & PlayerIDMask) >> PlayerIDMaskShift;
                int compPlayerID = compPlayerIDBeginning;

                if (compPlayerID == 3) {
                    if (PlayerID != entry.PlayerID) {
                        compPlayerID--;
                    }
                }

                if (compPlayerID == 2) {
                    if (!IsU8(entry.PlayerID) || !IsU8(PlayerID)) {
                        compPlayerID--;
                    }
                }

                if (compPlayerID == 1) {
                    if (!IsU16(entry.PlayerID) || !IsU16(PlayerID)) {
                        compPlayerID--;
                    }
                }

                if (compPlayerID != compPlayerIDBeginning) {
                    comp = (ushort) SetBitmapValue(comp, compPlayerID, PlayerIDMask, PlayerIDMaskShift);
                }


                // -------------------------------------
                //                 Time
                // -------------------------------------
                int compTimeBeginning = (comp & TimeMask) >> TimeMaskShift;
                int compTime = compTimeBeginning;
                int timeDelta = entry.TimeDelta - entryPrevious.TimeDelta;

                if (compTime == 3) {
                    if (Time != entry.TimeDelta) {
                        compTime--;
                    }
                }

                // Delta value too big to be a byte
                if (compTime == 2) {
                    if (!IsU8(timeDelta)) {
                        compTime--;
                    }
                }

                // Delta value too big to be an ushort
                if (compTime == 1) {
                    if (!IsU16(timeDelta)) {
                        compTime--;
                    }
                }

                if (compTime != compTimeBeginning) {
                    comp = (ushort) SetBitmapValue(comp, compTime, TimeMask, TimeMaskShift);
                }

                // Oh and only add to the delta array if Count is less than the possible amount of entries to not go out of bounds
                if (Count < BulkCompEntries) {
                    TimeDeltaArray[Count-1] = timeDelta;
                }


                // -------------------------------------
                //                Index
                // -------------------------------------
                int compIndexBeginning = (comp & IndexMask) >> IndexMaskShift;
                int compIndex = compIndexBeginning;

                // If we don't do this, the values will be all wrong
                if (EntryByteSize == 0 && compIndexBeginning == 6) {
                    entryPrevious.Index += (Count - 1) * IndexDeltaArray[0];
                }

                int indexDelta = entry.Index - entryPrevious.Index;

                // Values differ
                if (compIndex == 7) {
                    if (Index != entry.Index) {
                        compIndex--;
                    }
                }

                // Delta values differ
                if (compIndex == 6 && Count > 1) {
                    if (indexDelta != IndexDeltaArray[0]) {
                        compIndex--;
                    }
                }

                //  Delta value too big to be a signed byte
                if (compIndex == 5) {
                    if (!IsInt8(indexDelta) || !IsInt8(IndexDeltaArray[0])) {
                        compIndex--;
                    }
                }

                // Delta value too big to be a short
                if (compIndex == 4) {
                    if (!IsInt16(indexDelta) || !IsInt16(IndexDeltaArray[0])) {
                        compIndex--;
                    }
                }

                // Seeing if the new block makes the entires not be in the same chunk
                IndexHasComp1 = IndexHasComp1to3[0];
                IndexHasComp2 = IndexHasComp1to3[1];
                IndexHasComp3 = IndexHasComp1to3[2];
                UpdateChunkBooleans(entry.Index);
                
                // Block is not in the 64x32x32 chunk
                if (compIndex == 3) {
                    if (!IndexHasComp1to3[0]) {
                        compIndex--;
                    }
                }

                // Block is not in the 32x64x32 chunk
                if (compIndex == 2) {
                    if (!IndexHasComp1to3[1]) {
                        compIndex--;
                    }
                }

                // Block is not in the 32x32x64 chunk
                if (compIndex == 1) {
                    if (!IndexHasComp1to3[2]) {
                        compIndex--;
                    }
                }

                // And then finally change the compression value if it has indeed dropped
                if (compIndex != compIndexBeginning) {
                    comp = (ushort) SetBitmapValue(comp, compIndex, IndexMask, IndexMaskShift);
                }

                // Oh and only add to the delta array if Count is less than the possible amount of entries to not go out of bounds
                if (Count < BulkCompEntries) {
                    IndexDeltaArray[Count-1] = indexDelta;
                }
                

                // -------------------------------------
                //                OldRaw
                // -------------------------------------
                if ((comp & OldRawMask) != 0 && OldRaw != entry.OldRaw) {
                    comp ^= OldRawMask;
                }


                // -------------------------------------
                //                NewRaw
                // -------------------------------------
                if ((comp & NewRawMask) != 0 && NewRaw != entry.NewRaw) {
                    comp ^= NewRawMask;
                }


                // -------------------------------------
                //                 Flags
                // -------------------------------------
                int compFlagsBeginning = (comp & FlagsMask) >> FlagsMaskShift;
                int compFlags = compFlagsBeginning;

                if (compFlags == 3) {
                    if (Flags != entry.Flags) {
                        compFlags--;
                    }
                }

                if (compFlags == 2) {
                    if (!IsU8(entry.Flags) || !IsU8(Flags)) {
                        compFlags--;
                    }
                }

                if (compFlags == 1) {
                    compFlags--;
                }

                if (compFlags != compFlagsBeginning) {
                    comp = (ushort) SetBitmapValue(comp, compFlags, FlagsMask, FlagsMaskShift);
                }
            }

            // And now let's check if with this new compression level (or just with the new entry) the byte size goes beyond the limit
            // We don't have to run ChunkByteSizeGet again if the compression level did not change
            if (Comp != comp) {
                int headerSize;
                int entrySize;
                if (ChunkByteSizeGet(comp, Count+1, out headerSize, out entrySize) > BlockSize) {
                    IsFull = true;
                    IndexHasComp1to3[0] = IndexHasComp1;
                    IndexHasComp1to3[1] = IndexHasComp2;
                    IndexHasComp1to3[2] = IndexHasComp3;
                    return;
                }

                HeaderByteSize = headerSize;
                EntryByteSize = entrySize;
            } else {
                if (HeaderByteSize + (Count+1) * EntryByteSize > BlockSize) {
                    IsFull = true;
                    IndexHasComp1to3[0] = IndexHasComp1;
                    IndexHasComp1to3[1] = IndexHasComp2;
                    IndexHasComp1to3[2] = IndexHasComp3;
                    return;
                }
            }

            // Updating the smallest and biggest indexes for bounds checking when decompressing
            if (entry.Index < IndexSmallest){
                IndexSmallest = entry.Index;
            }
            if (entry.Index > IndexBiggest) {
                IndexBiggest = entry.Index;
            }

            // Updating the biggest time for bounds checking when decompressing
            if (entry.TimeDelta < TimeSmallest) {
                TimeSmallest = entry.TimeDelta;
            }
            if (entry.TimeDelta > TimeBiggest) {
                TimeBiggest = entry.TimeDelta;
            }

            Comp = comp;
            if (Count < BulkCompEntries) {
               EntriesDecompressed.Add(entry); 
            }
            Count++;
        }

        public void Compress() {
            // Writing down the header first
            int idx = 0;
            WriteU16(Comp, Bulk, idx); idx += 2;
            WriteInt32(Count, Bulk, idx); idx += 4;
            
            if ((Comp & PlayerIDMask) >> PlayerIDMaskShift == 3) {
                WriteInt32(PlayerID, Bulk, idx); idx += 4;
            }

            // It only doesn't write to the header when no compression is present
            if ((Comp & TimeMask) >> TimeMaskShift != 0) {
                WriteInt32(Time, Bulk, idx); idx += 4;
            }

            switch((Comp & IndexMask) >> IndexMaskShift) {
                // Everything compressed
                case 7:
                    WriteInt32(Index, Bulk, idx); idx += 4;
                    break;
                // Delta compressed
                case 6:
                    WriteInt32(Index, Bulk, idx); idx += 4;
                    WriteInt32(IndexDeltaArray[0], Bulk, idx); idx += 4;
                    break;
                // Delta is at most a signed byte
                case 5:
                    WriteInt32(Index, Bulk, idx); idx += 4;
                    break;
                // Delta is at most a short
                case 4:
                    WriteInt32(Index, Bulk, idx); idx += 4;
                    break;
                // Blocks are in a 64x32x32 chunk
                case 3:
                    WriteU16(GetChunkIndex(0), Bulk, idx); idx += 2;
                    break;
                // Blocks are in a 32x64x32 chunk
                case 2:
                    WriteU16(GetChunkIndex(1), Bulk, idx); idx += 2;
                    break;
                // Blocks are in a 32x32x64 chunk
                case 1:
                    WriteU16(GetChunkIndex(2), Bulk, idx); idx += 2;
                    break;
                // No compression
                default:
                    break;
            }

            if ((Comp & OldRawMask) != 0) {
                Bulk[idx++] = OldRaw;
            }

            if ((Comp & NewRawMask) != 0) {
                Bulk[idx++] = NewRaw;
            }

            if((Comp & FlagsMask) >> FlagsMaskShift == 3) {
                WriteU16(Flags, Bulk, idx); idx += 2;
            }

            // Writing down the entries now
            if (EntryByteSize == 0) return;

            for (int i = 0; i < Count; i++) {
                BlockDBEntry entry = EntriesDecompressed.Items[i];

                switch ((Comp & PlayerIDMask) >> PlayerIDMaskShift) {
                    case 3: // Compressed everything
                        break;
                    case 2: // Can be represented as a byte. Will rarely happen but, since there are 4 levels, let's make use of it.
                        Bulk[idx++] = (byte) entry.PlayerID;
                        break;
                    case 1: // Can be represented as an ushort
                        WriteU16((ushort) entry.PlayerID, Bulk, idx); idx += 2;
                        break;
                    case 0: // Can't be compressed
                        WriteInt32(entry.PlayerID, Bulk, idx); idx += 4;
                        break;
                }
                switch ((Comp & TimeMask) >> TimeMaskShift) {
                    case 2:
                        if (i+1 < Count) {
                            Bulk[idx++] = (byte) TimeDeltaArray[i];
                        } else {
                            Bulk[idx++] = 0;
                        }
                        break;
                    case 1:
                        if (i+1 < Count) {
                            WriteU16((ushort) TimeDeltaArray[i], Bulk, idx); idx += 2;
                        } else {
                            WriteU16(0, Bulk, idx); idx += 2;
                        }
                        break;
                    case 0:
                        WriteInt32(entry.TimeDelta, Bulk, idx); idx += 4;
                        break;
                }
                switch ((Comp & IndexMask) >> IndexMaskShift) {
                    case 5:
                        if (i+1 < Count) {
                            Bulk[idx++] = (byte) IndexDeltaArray[i];
                        } else {
                            Bulk[idx++] = 0;
                        }
                        break;
                    case 4:
                        if (i+1 < Count) {
                            WriteInt16((short) IndexDeltaArray[i], Bulk, idx); idx += 2;
                        } else {
                            WriteInt16(0, Bulk, idx); idx += 2;
                        }
                        break;
                    case 3:
                        WriteU16(GetBlockRelativeIndex(ChunkDims[0], entry.Index), Bulk, idx); idx += 2;
                        break;
                    case 2:
                        WriteU16(GetBlockRelativeIndex(ChunkDims[1], entry.Index), Bulk, idx); idx += 2;
                        break;
                    case 1:
                        WriteU16(GetBlockRelativeIndex(ChunkDims[2], entry.Index), Bulk, idx); idx += 2;
                        break;
                    case 0:
                        WriteInt32(entry.Index, Bulk, idx); idx += 4;
                        break;
                }
                if ((Comp & OldRawMask) == 0) {
                    Bulk[idx++] = entry.OldRaw;
                }
                if ((Comp & NewRawMask) == 0) {
                    Bulk[idx++] = entry.NewRaw;
                }
                switch ((Comp & FlagsMask) >> FlagsMaskShift) {
                    case 3: // Compressed everything
                        break;
                    case 2: // Can be represented as a byte. Happens when both OldRaw and NewRaw's custom ID are < 768
                        Bulk[idx++] = (byte) entry.Flags;
                        break;
                    case 1:
                        goto case 0;
                    case 0: // Can't be compressed
                        WriteU16(entry.Flags, Bulk, idx); idx += 2;
                        break;
                }
            }
        }

        int ChunkByteSizeGet(ushort comp, int entryCount, out int headerSize, out int entrySize) {
            headerSize = ChunkHeaderMinSize;
            entrySize = 0;
            
            // PlayerID
            switch ((comp & PlayerIDMask) >> PlayerIDMaskShift) {
                case 3: headerSize += 4;                 break; // PlayerID compressed
                case 2:                  entrySize += 1; break; // PlayerID is a byte
                case 1:                  entrySize += 2; break; // PlayerID is an ushort
                case 0:                  entrySize += 4; break; // PlayerID is an int
            }

            // Time
            switch ((comp & TimeMask) >> TimeMaskShift) {
                case 3: headerSize += 4;                 break; // Time compressed
                case 2: headerSize += 4; entrySize += 1; break; // Delta is a byte
                case 1: headerSize += 4; entrySize += 2; break; // Delta is an ushort
                case 0:                  entrySize += 4; break; // No compression
            }

            // Index
            switch((comp & IndexMask) >> IndexMaskShift) {
                case 7: headerSize += 4;                 break; // Index compressed
                case 6: headerSize += 8;                 break; // Delta compressed
                case 5: headerSize += 4; entrySize += 1; break; // Delta is an sbyte
                case 4: headerSize += 4; entrySize += 2; break; // Delta is a short
                case 3: headerSize += 2; entrySize += 2; break; // Blocks are in 64x32x32 chunk
                case 2: headerSize += 2; entrySize += 2; break; // Blocks are in 32x64x32 chunk
                case 1: headerSize += 2; entrySize += 2; break; // Blocks are in 32x32x64 chunk
                case 0:                  entrySize += 4; break; // No compression
            }

            // OldRaw
            if ((comp & OldRawMask) != 0) {
                headerSize += 1;
            } else {
                entrySize += 1;
            }

            // NewRaw
            if ((comp & NewRawMask) != 0) {
                headerSize += 1;
            } else {
                entrySize += 1;
            }

            // Flags
            switch ((comp & FlagsMask) >> FlagsMaskShift) {
                case 3: headerSize += 2;                 break;       // Everything compressed
                case 2:                  entrySize += 1; break;       // Flags is a byte
                case 1:                                  goto case 0; // Not implemented
                case 0:                  entrySize += 2; break;       // No compression
            }

            return headerSize + entryCount * entrySize;
        }

        /// <returns> The amount of entries that have been decompressed. </returns>
        public unsafe int DecompressEntries(BlockDBEntry* ptr, ReadFilter filter, EntryAction TryOutput) {
            //System.Console.WriteLine(Convert.ToString(Comp, 2).PadLeft(16, '0'));
            //System.Console.WriteLine("Compressed values: Count: " + Count + " ID: " + PlayerID + " Time: " + Time + " Index: " + Index + " IndexDelta: " + IndexDeltaArray[0] +  " oldRaw: " + OldRaw + " newRaw: " + NewRaw);            

            switch (filter.Type) {
                case FilterType.FindChangesAt:
                    // Don't bother decompressing if the block index is not even within range
                    if (filter.Index < IndexSmallest || filter.Index > IndexBiggest) return 0;
                    break;
                case FilterType.FindChangesBy:
                    // This is probably good enough to set the beforeStart boolean
                    if (TimeSmallest < filter.StartTime) {
                        ptr->PlayerID = PlayerID;
                        ptr->TimeDelta = TimeSmallest;
                        TryOutput(*ptr);
                    }

                    // Don't bother decompressing if none of the entries are within the time region
                    if (TimeSmallest > filter.EndTime) return 0;

                    // Don't bother decompressing if the player is not even in this chunk
                    if ((Comp & PlayerIDMask) >> PlayerIDMaskShift == 3) {
                        bool noMatch = true;
                        for (int i = 0; i < filter.PlayerIDs.Length; i++) {
                            if (PlayerID == filter.PlayerIDs[i]) {
                                noMatch = false;
                                break;
                            }
                        }

                        if (noMatch) return 0;
                    }
                    
                    break;
            }

            // Handle the output of fully compressed entries, since Count can go beyond BulkSize and break bulk
            if (Count > BulkCompEntries) {
                if (filter.Type != FilterType.None) {
                    OutputFullyCompressedEntries(ptr, filter, TryOutput);
                    return 0;
                }
                
                ptr->PlayerID = PlayerID;
                ptr->TimeDelta = Time;
                ptr->Index = Index;
                ptr->OldRaw = OldRaw;
                ptr->NewRaw = NewRaw;
                ptr->Flags = Flags;

                return 1;
            }

            int idx = HeaderByteSize;
            int index = Index; // This one is affected by delta for delta compression
            int time = Time;   // So is this one
            for (int i = 0; i < Count; i++) {
                switch ((Comp & PlayerIDMask) >> PlayerIDMaskShift) {
                    case 3: ptr->PlayerID = PlayerID;                       break;
                    case 2: ptr->PlayerID = Bulk[idx++];                    break;
                    case 1: ptr->PlayerID = ReadU16(Bulk, idx);   idx += 2; break;
                    case 0: ptr->PlayerID = ReadInt32(Bulk, idx); idx += 4; break;
                }
                
                switch ((Comp & TimeMask) >> TimeMaskShift) {
                    case 3: ptr->TimeDelta = Time;                                       break;
                    case 2: ptr->TimeDelta = time; time += Bulk[idx++];                  break;
                    case 1: ptr->TimeDelta = time; time += ReadU16(Bulk, idx); idx += 2; break;
                    case 0: ptr->TimeDelta = ReadInt32(Bulk, idx);             idx += 4; break;
                }
                
                switch ((Comp & IndexMask) >> IndexMaskShift) {
                    case 7: ptr->Index = Index;                                               break;
                    case 6: ptr->Index = Index + i * IndexDeltaArray[0];                      break;
                    case 5: ptr->Index = index; index += (sbyte) Bulk[idx++];                 break;
                    case 4: ptr->Index = index; index += ReadInt16(Bulk, idx);      idx += 2; break;
                    case 3: ptr->Index = GetBlockWorldIndex(0, ReadU16(Bulk, idx)); idx += 2; break;
                    case 2: ptr->Index = GetBlockWorldIndex(1, ReadU16(Bulk, idx)); idx += 2; break;
                    case 1: ptr->Index = GetBlockWorldIndex(2, ReadU16(Bulk, idx)); idx += 2; break;
                    case 0: ptr->Index = ReadInt32(Bulk, idx);                      idx += 4; break;
                }
                
                switch (Comp & OldRawMask) {
                    case 0:  ptr->OldRaw = Bulk[idx++]; break;
                    default: ptr->OldRaw = OldRaw;      break;
                }
                
                switch (Comp & NewRawMask) {
                    case 0:  ptr->NewRaw = Bulk[idx++]; break;
                    default: ptr->NewRaw = NewRaw;      break;
                }
                
                switch ((Comp & FlagsMask) >> FlagsMaskShift) {
                    case 3: ptr->Flags = Flags;                        break;
                    case 2: ptr->Flags = Bulk[idx++];                  break;
                    case 0: ptr->Flags = ReadU16(Bulk, idx); idx += 2; break;
                }

                ptr++;
            }

            return Count;
        }

        unsafe void OutputFullyCompressedEntries(BlockDBEntry* ptr, ReadFilter filter, EntryAction TryOutput) {
            switch(filter.Type) {
                case FilterType.FindChangesAt:
                    ptr->PlayerID = PlayerID;
                    ptr->TimeDelta = Time;
                    ptr->Index = filter.Index;
                    ptr->OldRaw = OldRaw;
                    ptr->NewRaw = NewRaw;
                    ptr->Flags = Flags;
                    
                    if ((Comp & IndexMask) >> IndexMaskShift == 6) {
                        if ((ptr->Index - IndexSmallest) % IndexDeltaArray[0] != 0) return;
                        TryOutput(*ptr);
                    // This means that it's equal to 7 instead which, I'm gonna be real, I don't think will ever happen
                    } else {
                        for (int i = 0; i < Count; i++) {
                            TryOutput(*ptr);
                        }
                    }

                    break;
                case FilterType.FindChangesBy:
                    ptr->PlayerID = PlayerID;
                    ptr->TimeDelta = Time;
                    ptr->Index = Index + (Count - 1) * IndexDeltaArray[0]; // Getting the last index for backwards read;
                    ptr->OldRaw = OldRaw;
                    ptr->NewRaw = NewRaw;
                    ptr->Flags = Flags;

                    if ((Comp & IndexMask) >> IndexMaskShift >= 6) {
                        for (int i = 0; i < Count; i++) {
                            TryOutput(*ptr);
                            ptr->Index -= IndexDeltaArray[0];
                        }
                    }

                    break;
                case FilterType.OutputAll:
                    for (int i = 0; i < Count; i++) {
                        ptr->PlayerID = PlayerID;
                        ptr->TimeDelta = Time;
                        ptr->Index = Index + i * IndexDeltaArray[0];
                        ptr->OldRaw = OldRaw;
                        ptr->NewRaw = NewRaw;
                        ptr->Flags = Flags;
                        TryOutput(*ptr);
                    }

                    break;
            }
        }
        
        public unsafe int DecompressEntries() {
            fixed (BlockDBEntry* ptr = EntriesDecompressed.Items) {
                int count = DecompressEntries(ptr, ReadFilter.None, entry => { return EntryActionReturn.Success; });
                EntriesDecompressed.Count = count;
                return count;
            }
        }
        

        void EntryByteSizeSet() {
            EntryByteSize = 0;

            // PlayerID
            EntryOffsetPlayerID = EntryByteSize;
            switch((Comp & PlayerIDMask) >> PlayerIDMaskShift) {
                case 2: EntryByteSize += 1; break; // byte
                case 1: EntryByteSize += 2; break; // ushort
                case 0: EntryByteSize += 4; break; // int
            }
            
            // Time
            EntryOffsetTime = EntryByteSize;
            switch ((Comp & TimeMask) >> TimeMaskShift) {
                case 2: EntryByteSize += 1; break; // Delta is at most a byte
                case 1: EntryByteSize += 2; break; // Delta is at most an ushort
                case 0: EntryByteSize += 4; break; // No compression
            }
            
            // Index
            EntryOffsetIndex = EntryByteSize;
            switch((Comp & IndexMask) >> IndexMaskShift) {
                case 5: EntryByteSize += 1; break; // Delta is at most a signed byte
                case 4: EntryByteSize += 2; break; // Delta is at most a short
                case 3: EntryByteSize += 2; break; // Blocks are in a 64x32x32 chunk
                case 2: EntryByteSize += 2; break; // Blocks are in a 32x64x32 chunk
                case 1: EntryByteSize += 2; break; // Blocks are in a 32x32x64 chunk
                case 0: EntryByteSize += 4; break; // No compression
            }

            // OldRaw
            EntryOffsetOldRaw = EntryByteSize;
            if ((Comp & OldRawMask) == 0) {
                EntryByteSize += 1;
            }

            // NewRaw
            EntryOffsetNewRaw = EntryByteSize;
            if ((Comp & NewRawMask) == 0) {
                EntryByteSize += 1;
            }
            
            // Flags
            EntryOffsetFlags = EntryByteSize;
            switch((Comp & FlagsMask) >> FlagsMaskShift) {
                case 2: EntryByteSize += 1; break; // byte
                case 0: EntryByteSize += 2; break; // ushort
            }
        }

        /* Say your bitmap is looking like this 11100111 and you want
            to insert the value 3 in the mask   00011100. Then, since
            you have to shift left twice, you call the function
            SetBitmapValue(11100111 [binary], 3, 00011100 [binary], 2).
            What it will do is first wipe out that section, leaving
            11100011, then it will insert the value 3 (011) there, so
            it becomes 11101111 */
        static int SetBitmapValue(int bitmap, int value, int mask, int leftShiftIntoMask) {
            bitmap &= ~mask;
            bitmap |= (value << leftShiftIntoMask) & mask;
            return bitmap;
        }

        Vec3U16 GetChunkPosFromBlock(Vec3U16 chunk, int index) {
            int x, y, z;
            BlockDBFile.PosFromIndex(Dims, index, out x, out y, out z);
            return new Vec3U16(
                (ushort) (x / chunk.X),
                (ushort) (y / chunk.Y),
                (ushort) (z / chunk.Z)
            );
        }

        Vec3U16 GetChunkPos(Vec3U16 chunk, int chunkIndex) {
            int maxIndex = BlockDBFile.IndexFromPos(Dims, Dims.X - 1, Dims.Y - 1, Dims.Z - 1);
            Vec3U16 chunkDims = GetChunkPosFromBlock(chunk, maxIndex);
            chunkDims.X++; chunkDims.Y++; chunkDims.Z++;
            int x, y, z;
            BlockDBFile.PosFromIndex(chunkDims, chunkIndex, out x, out y, out z);
            return new Vec3U16((ushort) x, (ushort) y, (ushort) z);
        }

        ushort GetChunkIndex(int i) {
            int maxIndex = BlockDBFile.IndexFromPos(Dims, Dims.X - 1, Dims.Y - 1, Dims.Z - 1);
            Vec3U16 chunkDims = GetChunkPosFromBlock(ChunkDims[i], maxIndex);
            chunkDims.X++; chunkDims.Y++; chunkDims.Z++;
            return (ushort) BlockDBFile.IndexFromPos(chunkDims, IndexChunkPos[i].X, IndexChunkPos[i].Y, IndexChunkPos[i].Z);
        }

        int GetBlockWorldIndex(int i, ushort relativeIndex) {
            int x, y, z;
            BlockDBFile.PosFromIndex(ChunkDims[i], relativeIndex, out x, out y, out z);

            x += ChunkDims[i].X * IndexChunkPos[i].X;
            y += ChunkDims[i].Y * IndexChunkPos[i].Y;
            z += ChunkDims[i].Z * IndexChunkPos[i].Z;

            return BlockDBFile.IndexFromPos(Dims, x, y, z);
        }

        ushort GetBlockRelativeIndex(Vec3U16 chunk, int index) {
            int x, y, z;
            BlockDBFile.PosFromIndex(Dims, index, out x, out y, out z);
            x %= chunk.X;
            y %= chunk.Y;
            z %= chunk.Z;
            return (ushort) BlockDBFile.IndexFromPos(chunk, x, y, z);
        }

        bool IsBlockinChunk(Vec3U16 chunk, Vec3U16 chunkPos, int index) {
            Vec3U16 newChunkPos = GetChunkPosFromBlock(chunk, index);
            if (chunkPos.X == newChunkPos.X && chunkPos.Y == newChunkPos.Y && chunkPos.Z == newChunkPos.Z)
                return true;
            return false;
        }

        void UpdateChunkBooleans(int index) {
            if (IndexHasComp1to3[0] && !IsBlockinChunk(ChunkDims[0], IndexChunkPos[0], index)) IndexHasComp1to3[0] = false;
            if (IndexHasComp1to3[1] && !IsBlockinChunk(ChunkDims[1], IndexChunkPos[1], index)) IndexHasComp1to3[1] = false;
            if (IndexHasComp1to3[2] && !IsBlockinChunk(ChunkDims[2], IndexChunkPos[2], index)) IndexHasComp1to3[2] = false;
        }

        static int ReadInt32(byte[] bulk, int idx) {
            return bulk[idx]            |
                  (bulk[idx + 1] << 8)  |
                  (bulk[idx + 2] << 16) |
                  (bulk[idx + 3] << 24);
        }

        static void WriteInt32(int value, byte[] bulk, int idx) {
            bulk[idx++] = (byte) value;
            bulk[idx++] = (byte) (value >> 8);
            bulk[idx++] = (byte) (value >> 16);
            bulk[idx++] = (byte) (value >> 24);
        }

        static ushort ReadU16(byte[] array, int offset) {
            return (ushort)(array[offset] | array[offset + 1] << 8);
        }
        
        static void WriteU16(ushort value, byte[] array, int index) {
            array[index++] = (byte)(value);
            array[index++] = (byte)(value >> 8);
        }

        static short ReadInt16(byte[] array, int offset) {
            return (short)(array[offset] | array[offset + 1] << 8);
        }
        
        static void WriteInt16(short value, byte[] array, int index) {
            array[index++] = (byte)(value);
            array[index++] = (byte)(value >> 8);
        }

        static bool IsU8(int value) {
            return value <= Byte.MaxValue && value >= Byte.MinValue;
        }

        static bool IsInt8(int value) {
            return value <= SByte.MaxValue && value >= SByte.MinValue;
        }

        static bool IsU16(int value) {
            return value <= UInt16.MaxValue && value >= UInt16.MinValue;
        }

        static bool IsInt16(int value) {
            return value <= Int16.MaxValue && value >= Int16.MinValue;
        }
    }
}