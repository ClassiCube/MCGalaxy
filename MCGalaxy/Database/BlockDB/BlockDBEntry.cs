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
using System.Runtime.InteropServices;
using BlockID = System.UInt16;

namespace MCGalaxy.DB 
{
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct BlockDBEntry 
    {
        /// <summary> ID within Players table of player who made the change. </summary>
        public int PlayerID;
        
        /// <summary> Seconds since BlockDB.Epoch that this change occured at. </summary>
        public int TimeDelta;
        
        /// <summary> Packed coordinates of where the change occured at. </summary>
        public int Index;
        
        /// <summary> Raw block that was previously there before the change. </summary>
        public byte OldRaw;
        
        /// <summary> Raw block that is now there due to the change. </summary>
        public byte NewRaw;
        
        /// <summary> Flags for the block change. </summary>
        public ushort Flags;
        
        public BlockID OldBlock { 
            get { return (BlockID)(OldRaw | ((Flags & BlockDBFlags.OldExtended)  << 4)
                                          | ((Flags & BlockDBFlags.OldExtended2) << 3)
                                          | ((Flags & BlockDBFlags.OldExtended3) << 2)
                                          | ((Flags & BlockDBFlags.OldExtended4) << 1)
                                  );}
        }
        public BlockID NewBlock { 
            get { return (BlockID)(NewRaw | ((Flags & BlockDBFlags.NewExtended)  << 3)
                                          | ((Flags & BlockDBFlags.NewExtended2) << 2)
                                          | ((Flags & BlockDBFlags.NewExtended3) << 1)
                                          | ((Flags & BlockDBFlags.NewExtended4) << 0)
                                  );}
        }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]    
    public struct BlockDBCacheEntry {

        /// <summary> ID within Players table of player who made the change, and block flags </summary>
        /// <remarks> lowest 16 bits for block flags, 24 free bits, remaining 24 bits for player id. </remarks>
        public long Packed;
        
        /// <summary> Packed coordinates of where the change occured at. </summary>
        public int Index;
        
        /// <summary> Raw block that was previously there before the change. </summary>
        public byte OldRaw;
        
        /// <summary> Raw block that is now there due to the change. </summary>
        public byte NewRaw;
        
        /// <summary> Time offset for the block change. </summary>
        public ushort TimeDelta;
    }

    public static class BlockDBFlags {
        public const ushort ManualPlace = 0;
        public const ushort Painted     = 1;
        public const ushort Drawn       = 2;
        public const ushort Replaced    = 3;
        public const ushort Pasted      = 4;
        public const ushort Cut         = 5;
        public const ushort Filled      = 6;
        public const ushort Restored    = 7;
        public const ushort UndoOther   = 8;
        public const ushort UndoSelf    = 9;
        public const ushort RedoSelf    = 10;
        public const ushort FixGrass    = 11;
        public const ushort BlockEditBitmap  = 0xF;

        // The reason for the old and new to alternate is to make it easier to add more if needed
        public const ushort OldExtended  = 1 << 4;
        public const ushort NewExtended  = 1 << 5;
        public const ushort OldExtended2 = 1 << 6;
        public const ushort NewExtended2 = 1 << 7;
        public const ushort OldExtended3 = 1 << 8;
        public const ushort NewExtended3 = 1 << 9;
        public const ushort OldExtended4 = 1 << 10;
        public const ushort NewExtended4 = 1 << 11;
        

        public static ushort[] Flags_Ver1 = new ushort[] {
            1 << 0,     // ManualPlace
            1 << 1,     // Painted
            1 << 2,     // Drawn
            1 << 3,     // Replaced
            1 << 4,     // Pasted
            1 << 5,     // Cut
            1 << 6,     // Filled
            1 << 7,     // Restored
            1 << 8,     // UndoOther
            1 << 9,     // UndoSelf
            1 << 10,    // RedoSelf
            1 << 11,    // FixGrass
            1 << 12,    // OldExtended2
            1 << 13,    // NewExtended2
            1 << 14,    // OldExtended
            1 << 15,    // NewExtended
        };
    }
}
