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
using MCGalaxy.Maths;
using MCGalaxy.Util;
using MCGalaxy.Events.PlayerEvents;

namespace MCGalaxy.DB 
{   
    public unsafe sealed class DBUpdater
    {
        public static bool Updating;
        public const int BulkEntries = BlockDBFile.BulkEntries;

        // Used for lazy updating
        public static void CheckForUpdates(Player p, Level lvl){
            if (lvl.isBlockDBUpdating) return;

            string path = BlockDBFile.FilePath(lvl.name);
            if (!File.Exists(path)) return;

            // Stop early if version is already updated
            using (Stream s = File.OpenRead(path)) {
                Vec3U16 dims;
                BlockDBFile format = BlockDBFile.ReadHeader(s, out dims);
                
                if (format.Version >= BlockDBFile.LatestVersion) return;
            }

            try {
                lvl.isBlockDBUpdating = true;
                if (BlockDBFile.CountEntries(lvl.name) > 1000000) p.Message("&WLevel started updating its block DB (over 1,000,000 entries). This might take a while.");
                Update(lvl.name);
            } finally {
                lvl.isBlockDBUpdating = false;
            }
        }

        // Used through /server blockdbupgrader or /server blockdbupdater
        public static void UpdateAll() {
            string[] levels = LevelInfo.AllMapNames();
            current = 0;
            count = levels.Length;
            foreach (string lvlname in levels) {
                try {
                    Update(lvlname);
                } finally {
                    current++;
                }
            }
        }

        public static void Update(string lvlname){
            string path = BlockDBFile.FilePath(lvlname);
            string tempPath = BlockDBFile.TempPath(lvlname);
            if (!File.Exists(path)) return;

            Vec3U16 dims;
            BlockDBFile format;
            using (Stream s = File.OpenRead(path)) {
                format = BlockDBFile.ReadHeader(s, out dims);
            }

            if (format.Version >= BlockDBFile.LatestVersion) return;

            FastList<BlockDBEntry> entries = new FastList<BlockDBEntry>(BulkEntries+1);
            using (Stream src = File.OpenRead(path), dst = File.Create(tempPath)){
                BlockDBFile.WriteHeader(dst, dims);

                format.ReadForward(src, dims, BlockDBFile.ReadFilter.OutputAll, entry => {
                    ApplyFix(format, ref entry);

                    if (entries.Count == BulkEntries) {
                        BlockDBFile.Format.WriteEntries(dst, dims, entries);
                        entries.Clear();
                    }
                    
                    entries.Add(entry);
                    return BlockDBFile.EntryActionReturn.Success;
                });

                if (entries.Count > 0) {
                    BlockDBFile.Format.WriteEntries(dst, dims, entries);
                }
            }

            File.Delete(path);
            File.Move(tempPath, path);
        }

        // Everything below here is used by UpdateAll only
        public static void Lock() {
            Updating = true;
            Logger.Log(LogType.SystemActivity, "Kicking players and unloading levels..");
            OnPlayerStartConnectingEvent.Register(ConnectingHandler, Priority.System_Level);
            
            Player[] players = PlayerInfo.Online.Items;
            foreach (Player p in players) {
                p.Leave("Updating BlockDB. Check back later!");
            }
            
            Level[] levels = LevelInfo.Loaded.Items;
            foreach (Level lvl in levels) {
                if (!lvl.Unload()) {
                    lvl.SaveBlockDBChanges();
                }
            }

            Logger.Log(LogType.SystemActivity, "Kicked all players and unloaded levels.");
        }
        
        public static void Unlock() {
            OnPlayerStartConnectingEvent.Unregister(ConnectingHandler);
            Logger.Log(LogType.SystemActivity, "&Update finished!");
            Updating = false;
        }
        
        static void ConnectingHandler(Player p, string mppass) {
            p.Leave("Updating BlockDB (" + Progress + "). Check back later!");
            p.cancelconnecting = true;
        }

        internal static int current, count;
        internal static string Progress { get { return current + " / " + count; } }

        public static void ApplyFix(BlockDBFile format, ref BlockDBEntry entry) {
            switch (format.Version) {
                // V1's flags were structured like so:
                // [1 bit for new extended 2][1 bit for old extended 2][1 bit for new extended 1][1 bit for old extended 1][12 bits for placement flags]
                // The extended bits are for block ID, which hold only up to 1 byte, so the flags hold those extra 2 bits
                // V2 makes that 4 bits instead of 2. To make space for it, the 12 bits of placement flags were changed to just 4 bits
                // This is possible because the placement flags were originally thought to not be mutually exclusive, but they ended up being anyway
                // So V2 changes the placement flags to go from bit masks to just a numerical 1-12.
                case 1:
                    ushort flags = 0;
                    
                    // First the placement flag
                    for (ushort i = 0; i <= 11; i++) {
                        if ((entry.Flags & BlockDBFlags.Flags_Ver1[i]) != 0) {
                            flags = i;
                            break;
                        }
                    }

                    // Now the block IDs:
                    if ((entry.Flags & BlockDBFlags.Flags_Ver1[14]) != 0) flags |= BlockDBFlags.OldExtended;
                    if ((entry.Flags & BlockDBFlags.Flags_Ver1[15]) != 0) flags |= BlockDBFlags.NewExtended;
                    if ((entry.Flags & BlockDBFlags.Flags_Ver1[12]) != 0) flags |= BlockDBFlags.OldExtended2;
                    if ((entry.Flags & BlockDBFlags.Flags_Ver1[13]) != 0) flags |= BlockDBFlags.NewExtended2;

                    entry.Flags = flags;
                    break;
            }
        }
    }
}