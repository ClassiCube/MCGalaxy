/*
    Copyright 2015-2024 MCGalaxy
        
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
using System.Collections.Generic;
using MCGalaxy.Maths;
using MCGalaxy.Util;
using System.Diagnostics;

namespace MCGalaxy.DB 
{   
    public unsafe abstract class BlockDBFile 
    {        
        public abstract ushort Version { get; }
        public abstract int HeaderSize { get; }

        public const ushort LatestVersion = 2;
        public const int HeaderSizeMin = 16;

        public const int BulkEntries = 4096;
        public const int BlockSize = 4096;
        public const int HeaderEntries = 1;

        public const int HeaderIndexVersion = 8;  // 2 bytes
        public const int HeaderIndexDimsX   = 10; // 2 bytes
        public const int HeaderIndexDimsY   = 12; // 2 bytes
        public const int HeaderIndexDimsZ   = 14; // 2 bytes

        public static BlockDBFile V1 = new BlockDBFile_V1();
        public static BlockDBFile V2 = new BlockDBFile_V2();

        // Latest version
        public static BlockDBFile Format = V2;
        
        public static string FilePath(string map) { return "blockdb/" + map + ".cbdb"; }
        public static string DumpPath(string map) { return "blockdb/" + map + ".dump"; }
        public static string TempPath(string map) { return "blockdb/" + map + ".temp"; }

        // This is a struct which a BlockDBFile implementation can optionally account for.
        // It's meant for implementations to be able to have full knowledge of the entries being searched for, which can increase performance.
        public struct ReadFilter {
            public FilterType Type;
            public int        Index;
            public int[]      PlayerIDs;
            public int        StartTime;
            public int        EndTime;
            
            ReadFilter(FilterType type, int index, int[] playerIDs, int start, int end) {
                Type      = type;
                Index     = index;
                PlayerIDs = playerIDs;
                StartTime = start;
                EndTime   = end;
            }

            public enum FilterType {
                None,
                OutputAll,
                FindChangesAt,
                FindChangesBy,
            }

            public static ReadFilter None {
                get { return new ReadFilter(FilterType.None, 0, null, 0, 0); }
            }

            public static ReadFilter OutputAll {
                get { return new ReadFilter(FilterType.OutputAll, 0, null, 0, 0); }
            }
            
            public static ReadFilter FindChangesAt(int index) {
                return new ReadFilter(FilterType.FindChangesAt, index, null, 0, 0);
            }

            public static ReadFilter FindChangesBy(int[] playerIDs, int start, int end) {
                return new ReadFilter(FilterType.FindChangesBy, 0, playerIDs, start, end);
            }
        }

        /// <summary> The return value of EntryAction </summary>
        public enum EntryActionReturn {
            Success,
            GenericFailure,
            TimeBeforeStart,
            TimeAfterEnd,
            NotMatchingPlayer,
            NotMatchingIndex,

        }

        public static void WriteHeader(Stream s, Vec3U16 dims, BlockDBFile format) {
            byte[] header = new byte[Math.Max(format.HeaderSize, 64)];

            NetUtils.Write("CBDB_MCG", header, 0, false);
            WriteU16(format.Version, header, HeaderIndexVersion);
            WriteU16(dims.X, header, HeaderIndexDimsX);
            WriteU16(dims.Y, header, HeaderIndexDimsY);
            WriteU16(dims.Z, header, HeaderIndexDimsZ);
            s.Write(header, 0, format.HeaderSize);
        }

        public static void WriteHeader(Stream s, Vec3U16 dims) {
            WriteHeader(s, dims, Format);
        }

        public static BlockDBFile ReadHeader(Stream s, out Vec3U16 dims) {
            dims = default(Vec3U16);
            byte[] header = new byte[HeaderSizeMin];
            s.Position = 0;
            StreamUtils.ReadFully(s, header, 0, header.Length);
            
            // Check constants are expected
            // TODO: check 8 byte string identifier
            ushort fileVersion = ReadU16(header, HeaderIndexVersion);

            // Incompatible versions
            if (fileVersion > LatestVersion){
                throw new NotSupportedException("Reading a block DB file with a version higher than supported: (Current version: " + LatestVersion + ")  (File version: " + fileVersion + ")");
            }
            
            dims.X = ReadU16(header, HeaderIndexDimsX);
            dims.Y = ReadU16(header, HeaderIndexDimsY);
            dims.Z = ReadU16(header, HeaderIndexDimsZ);

            return GetFormat(fileVersion);
        }

        public static BlockDBFile GetFormat(ushort version) {
            switch (version) {
                case 2:  return V2;
                case 1:  return V1;
                default: return Format;
            }
        }
        
        /// <summary> Does an action to entry. </summary>
        /// <returns> one of the EntryActionReturn enums. </returns>
        public delegate EntryActionReturn EntryAction(BlockDBEntry entry);

        public abstract void WriteEntries(Stream s, Vec3U16 dims, FastList<BlockDBEntry> entries);

        public abstract void WriteEntries(Stream s, Vec3U16 dims, BlockDBCache cache);

        /// <summary> Resizes the block index of the block DB file in an implementation-based manner </summary>
        public abstract void ResizeFile(Stream src, Stream dst, BlockDB db, Vec3U16 dims);

        /// <summary> Iterates through the stream to read the BlockDBEntries. Calls TryOutput to attempt to output the entry. </summary>
        public abstract void ReadForward(Stream s, Vec3U16 dims, ReadFilter filter, EntryAction TryOutput);

        /// <summary> Iterates through the stream to read the BlockDBEntries. Calls TryOutput to attempt to output the entry. </summary>
        public abstract void ReadBackward(Stream s, Vec3U16 dims, ReadFilter filter, EntryAction TryOutput);

        /// <summary> Returns number of entries in the backing file. </summary>
        public abstract long CountEntries(Stream s);

        /// <summary> Deletes the backing file on disc if it exists. </summary>
        public static void DeleteBackingFile(string map) {
            string path = FilePath(map);
            if (!File.Exists(path)) return;
            File.Delete(path);
        }
        
        /// <summary> Moves the backing file on disc if it exists. </summary>
        public static void MoveBackingFile(string srcMap, string dstMap) {
            string srcPath = FilePath(srcMap), dstPath = FilePath(dstMap);
            if (!File.Exists(srcPath)) return;
            if (File.Exists(dstPath)) File.Delete(dstPath);
            File.Move(srcPath, dstPath);
        }
        
        public static void ResizeBackingFile(BlockDB db, string path) {
            Logger.Log(LogType.BackgroundActivity, "Resizing BlockDB for " + db.MapName);
            System.Console.WriteLine("Resizing BlockDB for " + db.MapName);
            string tempPath = TempPath(db.MapName);
            
            using (Stream src = File.OpenRead(path), dst = File.Create(tempPath)) {
                Vec3U16 dims;
                BlockDBFile format = ReadHeader(src, out dims);
                WriteHeader(dst, db.Dims, format);
                format.ResizeFile(src, dst, db, dims);
            }
            
            File.Delete(path);
            File.Move(tempPath, path);
        }
        
        
        /// <summary> Returns number of entries in the backing file on disc if it exists. </summary>
        public static long CountEntries(string map) {
            string path = FilePath(map);
            if (!File.Exists(path)) return 0;

            using (Stream src = new FileStream(path, FileMode.OpenOrCreate, FileAccess.Read, FileShare.ReadWrite)) {
                Vec3U16 dims;
                BlockDBFile format = ReadHeader(src, out dims);
                return format.CountEntries(src);
            }
        }
        
        /// <summary> Iterates from the very oldest to newest entry in the BlockDB. </summary>
        public void FindChangesAt(Stream s, Vec3U16 dims, int index, Action<BlockDBEntry> output) {
            ReadForward(s, dims, ReadFilter.FindChangesAt(index), entry => {
                if (entry.Index != index) return EntryActionReturn.NotMatchingIndex;
                
                output(entry);
                return EntryActionReturn.Success;
            });
        }
        
        /// <summary> Iterates from the very newest to oldest entry in the BlockDB. </summary>
        /// <returns> whether an entry before start time was reached. </returns>
        public bool FindChangesBy(Stream s, Vec3U16 dims, int[] ids, int start, int end, Action<BlockDBEntry> output) {
            bool beforeStart = false;

            ReadBackward(s, dims, ReadFilter.FindChangesBy(ids, start, end), entry => {
                if (entry.TimeDelta < start) { beforeStart = true; return EntryActionReturn.TimeBeforeStart; }
                if (entry.TimeDelta > end) return EntryActionReturn.TimeAfterEnd;

                for (int i = 0; i < ids.Length; i++) {
                    if (entry.PlayerID == ids[i]) {
                        output(entry);
                        return EntryActionReturn.Success;
                    }
                }

                return EntryActionReturn.NotMatchingPlayer; 
            });

            return beforeStart;
        }

        public static void PosFromIndex(Vec3U16 dims, int index, out int x, out int y, out int z) {
            x = index % dims.X;
            y = (index / dims.X) / dims.Z;
            z = (index / dims.X) % dims.Z;
        }

        public static int IndexFromPos(Vec3U16 dims, int x, int y, int z) {
            return x + dims.X * (z + dims.Z * y);
        }

        public static ushort ReadU16(byte[] array, int offset) {
            return (ushort)(array[offset] | array[offset + 1] << 8);
        }
        
        public static void WriteU16(ushort value, byte[] array, int index) {
            array[index++] = (byte)(value);
            array[index++] = (byte)(value >> 8);
        }

        public static int ReadInt32(byte[] bulk, int idx) {
            return bulk[idx]            |
                  (bulk[idx + 1] << 8)  |
                  (bulk[idx + 2] << 16) |
                  (bulk[idx + 3] << 24);
        }

        public static void WriteInt32(int value, byte[] bulk, int idx) {
            bulk[idx++] = (byte) value;
            bulk[idx++] = (byte) (value >> 8);
            bulk[idx++] = (byte) (value >> 16);
            bulk[idx++] = (byte) (value >> 24);
        }

        public static long ReadInt64(byte[] bulk, int idx) {
            return (long) bulk[idx]            |
                  ((long) bulk[idx + 1] << 8)  |
                  ((long) bulk[idx + 2] << 16) |
                  ((long) bulk[idx + 3] << 24) |
                  ((long) bulk[idx + 4] << 32) |
                  ((long) bulk[idx + 5] << 40) |
                  ((long) bulk[idx + 6] << 48) |
                  ((long) bulk[idx + 7] << 56);
        }

        public static void WriteInt64(long value, byte[] bulk, int idx) {
            bulk[idx++] = (byte) value;
            bulk[idx++] = (byte) (value >> 8);
            bulk[idx++] = (byte) (value >> 16);
            bulk[idx++] = (byte) (value >> 24);
            bulk[idx++] = (byte) (value >> 32);
            bulk[idx++] = (byte) (value >> 40);
            bulk[idx++] = (byte) (value >> 48);
            bulk[idx++] = (byte) (value >> 56);
        }
    }
}