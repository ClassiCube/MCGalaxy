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
using MCGalaxy.Events.BlockDBEvents;
using MCGalaxy.Util;
using MCGalaxy.Maths;

namespace MCGalaxy.DB 
{
    public unsafe sealed class BlockDB 
    {   
        /// <summary> Dimensions used to pack coordinates into an index. </summary>
        /// <remarks> May be different from actual level's dimensions, such as when the level has been resized. </remarks>
        public Vec3U16 Dims;
        
        /// <summary> The map/level name associated with this BlockDB. </summary>
        public string MapName;
        
        /// <summary> Base point in time that all time deltas are offset from.</summary>
        /// <remarks> If we keep using int for seconds, this will overflow in 2078. </remarks>
        public static DateTime Epoch = new DateTime(2010, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        /// <summary> The path of this BlockDB's backing file on disc. </summary>
        public string FilePath { get { return BlockDBFile.FilePath(MapName); } }
        
        /// <summary> In-memory list of recent BlockDB changes. </summary>
        public BlockDBCache Cache = new BlockDBCache();
        
        /// <summary> Used to synchronise access to the in-memory and on-disc BlockDB entries. </summary>
        public readonly IReaderWriterLock Locker;
        
        public BlockDB(Level lvl) {
            MapName       = lvl.name;
            Cache.Enabled = lvl.Config.UseBlockDB; 
            ReadDimensions();
            Locker = new IReaderWriterLock();
            
            if (Dims.X < lvl.Width)  Dims.X = lvl.Width;
            if (Dims.Y < lvl.Height) Dims.Y = lvl.Height;
            if (Dims.Z < lvl.Length) Dims.Z = lvl.Length;
            Cache.Dims = Dims;
        }
        
        void ReadDimensions() {
            string path = FilePath;
            if (!File.Exists(path)) return;
            
            using (Stream s = OpenRead(path))
                BlockDBFile.ReadHeader(s, out Dims);
        }

        /// <summary> Flushes the entries from the in-memory cache to disc. </summary>
        /// <remarks> You must lock using Locker.AccquireWrite() **before** entering this method. </remarks>
        public void FlushCache() {
            if (Cache.Head == null) return;
            
            string path = FilePath;
            bool cancel = false;
            OnBlockDBSaveEvent.Call(this, ref path, ref cancel);
            if (cancel) return;
            
            BlockDBFile format = ValidateBackingFile(path);
            using (Stream s = OpenReadWrite(path)) {
                // This truncates the lower 4 bits off - so e.g. if a power off occurred
                // and 21 bytes were in the file, this sets the position to byte 16
                // Actually, you should let the version implementation handle the truncating
                format.WriteEntries(s, Dims, Cache);
                Cache.Clear();
            }
        }
        
        /// <summary> Counts the total number of entries of BlockDB entries in memory and on disc. </summary>
        public long TotalEntries() {
            using (IDisposable rLock = Locker.AccquireRead(5 * 1000)) {
                if (rLock != null) {
                    return Cache.Count + BlockDBFile.CountEntries(MapName);
                }
                return -1;
            }
        }

        
        /// <summary> Outputs all block changes which affect the given coordinates. </summary>
        /// <remarks> You must lock using Locker.AccquireRead() **before** entering this method. </remarks>
        public void FindChangesAt(ushort x, ushort y, ushort z, Action<BlockDBEntry> output) {
            string path = FilePath;
            if (!File.Exists(path)) { FindInMemoryAt(x, y, z, output); return; }
            Vec3U16 dims;
            
            using (Stream s = OpenRead(path)) {
                BlockDBFile format = BlockDBFile.ReadHeader(s, out dims);
                if (x >= dims.X || y >= dims.Y || z >= dims.Z) return;
                
                int index = (y * dims.Z + z) * dims.X + x;
                format.FindChangesAt(s, dims, index, output);
            }
            FindInMemoryAt(x, y, z, output);
        }
        
        void FindInMemoryAt(ushort x, ushort y, ushort z, Action<BlockDBEntry> output) {
            int index = (y * Dims.Z + z) * Dims.X + x;
            BlockDBCacheNode node = Cache.Tail;
            while (node != null) {
                BlockDBCacheEntry[] entries = node.Entries;
                int count = node.Count;
                
                for (int i = 0; i < count; i++) 
                {
                    if (entries[i].Index != index) continue;
                    BlockDBEntry entry = node.Unpack(entries[i]);
                    output(entry);
                }
                lock (Cache.Locker) node = node.Next;
            }
        }
        
        /// <summary> Outputs all block changes by the given players. </summary>
        /// <remarks> You must lock using Locker.AccquireRead() **before** entering this method. </remarks>
        /// <returns> whether an entry before start time was reached. </returns>
        public bool FindChangesBy(int[] ids, DateTime start, DateTime end,
                                  out Vec3U16 dims, Action<BlockDBEntry> output) {
            int startDelta = ClampDelta(start.Subtract(Epoch));
            int endDelta   = ClampDelta(end.Subtract(Epoch));
            
            dims = Dims;
            if (FindInMemoryBy(ids, startDelta, endDelta, output)) return true;
            string path = FilePath;
            
            if (!File.Exists(path)) return false;
            using (Stream s = OpenRead(path)) {
                BlockDBFile format = BlockDBFile.ReadHeader(s, out dims);
                return format.FindChangesBy(s, dims, ids, startDelta, endDelta, output);
            }
        }
        
        bool FindInMemoryBy(int[] ids, int startDelta, int endDelta, Action<BlockDBEntry> output) {
            BlockDBCacheNode node = Cache.Head;
            while (node != null) {
                int count = node.Count;
                BlockDBCacheEntry[] entries = node.Entries;
                
                for (int i = count - 1; i >= 0; i--) 
                {
                    BlockDBEntry entry = node.Unpack(entries[i]);
                    if (entry.TimeDelta < startDelta) return true;
                    if (entry.TimeDelta > endDelta) continue;
                    
                    for (int j = 0; j < ids.Length; j++) 
                    {
                        if (entry.PlayerID != ids[j]) continue;
                        output(entry); break;
                    }
                }
                lock (Cache.Locker) node = node.Prev;
            }
            return false;
        }
        
        static int ClampDelta(TimeSpan delta) {
            long secs = (long)delta.TotalSeconds;
            if (secs < int.MinValue) return int.MinValue;
            if (secs > int.MaxValue) return int.MaxValue;
            return (int)secs;
        }
        
        
        /// <summary> Deletes the backing file on disc if it exists. </summary>
        public void DeleteBackingFile() {
            string path = FilePath;
            
            using (IDisposable writeLock = Locker.AccquireWrite()) {
                if (!File.Exists(path)) return;
                File.Delete(path);
            }
        }

        /// <summary> Checks if the backing file exists on disc, and if not, creates it.
        /// Also recreates the backing file if dimensions on disc are less than those in memory. </summary>
        BlockDBFile ValidateBackingFile(string path) {
            BlockDBFile format = BlockDBFile.Format;
            Vec3U16 fileDims;

            if (!File.Exists(path)) {
                using (Stream s = OpenWrite(path)) {
                    fileDims = Dims;
                    BlockDBFile.WriteHeader(s, fileDims);
                }
            } else {
                using (Stream s = OpenRead(path)) {
                    format = BlockDBFile.ReadHeader(s, out fileDims);
                }
                if (fileDims.X < Dims.X || fileDims.Y < Dims.Y || fileDims.Z < Dims.Z) {
                    BlockDBFile.ResizeBackingFile(this, path);
                }
            }
            return format;
        }
        
                
        static FileStream OpenWrite(string path) { 
            return new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete); 
        }
        
        static FileStream OpenRead(string path) {
            return new FileStream(path, FileMode.OpenOrCreate, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); 
        }

        static FileStream OpenReadWrite(string path) {
            return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete); 
        }
    }
}
