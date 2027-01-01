/*
    Copyright 2011 MCForge
        
    Dual-licensed under the    Educational Community License, Version 2.0 and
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
using System.Collections.Generic;
using MCGalaxy.Blocks.Physics;
using MCGalaxy.Maths;
using BlockID = System.UInt16;
using BlockRaw = System.Byte;

namespace MCGalaxy.Commands.Building {
    public sealed class CmdRestartPhysics : Command2 {
        public override string name { get { return "RestartPhysics"; } }
        public override string shortcut { get { return "rp"; } }
        public override string type { get { return CommandTypes.Building; } }
        public override bool museumUsable { get { return false; } }
        public override LevelPermission defaultRank { get { return LevelPermission.AdvBuilder; } }
        public override bool SuperUseable { get { return false; } }

        public override void Use(Player p, string message, CommandData data) {
            PhysicsArgs extraInfo = default(PhysicsArgs);
            message = message.ToLower();
            if (message.Length > 0 && !ParseArgs(p, message, ref extraInfo)) return;

            p.Message("Place or break two blocks to determine the edges.");
            p.MakeSelection(2, "Selecting region for &SRestart physics", extraInfo, DoRestart);
        }
        
        bool ParseArgs(Player p, string message, ref PhysicsArgs args) {
            string[] parts = message.SplitSpaces();
            if (parts.Length % 2 == 1) {
                p.Message("Number of parameters must be even");
                Help(p); return false;
            }
            byte type = 0, value = 0;
            byte extBits = 0;
            
            if (parts.Length >= 2) {
                if (!Parse(p, parts[0], parts[1], ref type, ref value, ref extBits)) return false;
                args.Type1 = type; args.Value1 = value;
            }
            if (parts.Length >= 4) {
                if (!Parse(p, parts[2], parts[3], ref type, ref value, ref extBits)) return false;
                args.Type2 = type; args.Value2 = value;
            }
            if (parts.Length >= 6) {
                p.Message("You can only use up to two types of physics."); return false;
            }
            
            args.ExtBlock = extBits;
            return true;
        }
        
        bool Parse(Player p, string name, string arg, ref byte type, ref byte value, ref byte isExt) {
            if (name == "revert") {
                BlockID block;
                if (!CommandParser.GetBlockIfAllowed(p, arg, "activate", out block)) return false;

                type = PhysicsArgs.Revert; value = (BlockRaw)block;
                isExt = (byte)(block >> Block.ExtendedShift);
                return true;
            }
            
            if (!CommandParser.GetByte(p, arg, "Value", ref value)) return false;
            
            switch (name) {
                    case "drop": type = PhysicsArgs.Drop; return true;
                    case "explode": type = PhysicsArgs.Explode; return true;
                    case "dissipate": type = PhysicsArgs.Dissipate; return true;
                    case "wait": type = PhysicsArgs.Wait; return true;
                    case "rainbow": type = PhysicsArgs.Rainbow; return true;
            }
            p.Message(name + " type is not supported.");
            return false;
        }
        
        bool DoRestart(Player p, Vec3S32[] m, object state, BlockID block) {
            PhysicsArgs args = (PhysicsArgs)state;
            List<int> buffer = new List<int>();
            Level lvl = p.level;
            
            int maxCount = args.Raw == 0 ?
                Server.Config.PhysicsRestartNormLimit : Server.Config.PhysicsRestartLimit;
            GetCandidates(p, lvl, m, maxCount, buffer);

            if (args.Raw == 0) {
                if (buffer.Count > maxCount) {
                    p.Message("Cannot restart more than {0} blocks.", maxCount);
                    p.Message("Tried to restart {0} blocks.", buffer.Count);
                    return false;
                }
            } else if (buffer.Count > maxCount) {
                p.Message("Tried to add physics to {0} blocks.", buffer.Count);
                p.Message("Cannot add physics to more than {0} blocks.", maxCount);
                return false;
            }

            foreach (int index in buffer) 
            {
                lvl.AddCheck(index, true, args);
            }
            p.Message("Activated {0} blocks.", buffer.Count);
            return true;
        }
        
        static void GetCandidates(Player p, Level lvl, Vec3S32[] m, 
                                  int maxCount, List<int> buffer) {
            ushort minX = (ushort)Math.Min(m[0].X, m[1].X), maxX = (ushort)Math.Max(m[0].X, m[1].X);
            ushort minY = (ushort)Math.Min(m[0].Y, m[1].Y), maxY = (ushort)Math.Max(m[0].Y, m[1].Y);
            ushort minZ = (ushort)Math.Min(m[0].Z, m[1].Z), maxZ = (ushort)Math.Max(m[0].Z, m[1].Z);
            
            for (ushort y = minY; y <= maxY; y++)
                for (ushort z = minZ; z <= maxZ; z++)
                    for (ushort x = minX; x <= maxX; x++)
            {
                int index; // TODO fast index calc, use FastGetBlock
                BlockID cur = lvl.GetBlock(x, y, z, out index);
                
                if (cur == Block.Air) continue;
                if (!lvl.CheckAffect(p, x, y, z, cur, Block.Air)) continue; // TODO check revert block rather than air
                if (buffer.Count > maxCount) return;
                
                buffer.Add(index);
            }
        }
        
        public override void Help(Player p) {
            p.Message("/restartphysics ([type] [num]) ([type2] [num2]) - Restarts every physics block in an area");
            p.Message("[type] will set custom physics for selected blocks");
            p.Message("Possible [types]: drop, explode, dissipate, wait, rainbow, revert");
            p.Message("/rp revert takes block names");
        }
    }
}
