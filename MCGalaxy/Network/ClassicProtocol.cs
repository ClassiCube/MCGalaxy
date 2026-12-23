/*
Copyright 2010 MCSharp team (Modified for use with MCZall/MCLawl/MCForge)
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
using System.Collections.Generic;
using System.Threading;
using MCGalaxy.Events.PlayerEvents;
using MCGalaxy.Events.ServerEvents;
using MCGalaxy.Maths;
using BlockID = System.UInt16;

namespace MCGalaxy.Network
{
    public class ClassicProtocol : IGameSession 
    {
        // these are checked very frequently, so avoid overhead of .Supports(
        bool hasEmoteFix, hasTwoWayPing, hasExtTexs, hasTextColors;
        bool hasHeldBlock, hasLongerMessages, hasAmpersand;
        
        bool finishedCpeLogin;
        int extensionCount;
        CpeExt[] extensions = CpeExtension.Empty;

        public ClassicProtocol(INetSocket s) {
            socket = s;
            player = new Player(s, this);
        }


        public override int MaxEntityID { get { return 254; } }

        protected override int HandlePacket(byte[] buffer, int offset, int left) {
            switch (buffer[offset]) {
                case Opcode.Ping:              return 1;
                case Opcode.Handshake:         return HandleLogin(buffer, offset, left);
                case Opcode.SetBlockClient:    return HandleBlockchange(buffer, offset, left);
                case Opcode.EntityTeleport:    return HandleMovement(buffer, offset, left);
                case Opcode.Message:           return HandleChat(buffer, offset, left);
                case Opcode.CpeExtInfo:        return HandleExtInfo(buffer, offset, left);
                case Opcode.CpeExtEntry:       return HandleExtEntry(buffer, offset, left);
                case Opcode.CpePlayerClick:    return HandlePlayerClicked(buffer, offset, left);
                case Opcode.CpeTwoWayPing:     return HandleTwoWayPing(buffer, offset, left);   
                case Opcode.CpePluginMessage:  return HandlePluginMessage(buffer, offset, left);
                case Opcode.CpeNotifyAction:   return HandleNotifyAction(buffer, offset, left);
                case Opcode.CpeNotifyPositionAction:   return HandleNotifyPositionAction(buffer, offset, left);

                case Opcode.CpeCustomBlockSupportLevel:
                    return left < 2 ? 0 : 2; // only ever one level anyways
                default:
                    player.Leave("Unhandled opcode \"" + buffer[offset] + "\"!", true);
                    return left;
            }
        }
        
        #if TEN_BIT_BLOCKS
        BlockID ReadBlock(byte[] buffer, int offset) {
            BlockID block;
            if (hasExtBlocks) {
                block = MemUtils.ReadU16_BE(buffer, offset);
            } else {
                block = buffer[offset];
            }
            
            if (block > Block.MaxRaw) block = Block.MaxRaw;
            return Block.FromRaw(block);
        }
        #else
        BlockID ReadBlock(byte[] buffer, int offset) { return Block.FromRaw(buffer[offset]); }
        #endif


#region Classic processing
        int HandleLogin(byte[] buffer, int offset, int left) {
            // protocol versions < 6 didn't have the usertype field,
            //  hence this two-packet-size-handling monstrosity
            const int old_size = 1 + 1 + 64 + 64;
            const int new_size = 1 + 1 + 64 + 64 + 1;
            // the packet must be at least old_size long
            if (left < old_size) return 0;  
            
            ProtocolVersion = buffer[offset + 1];
            // check size now that know whether usertype field is included or not
            int size = ProtocolVersion >= Server.VERSION_0020 ? new_size : old_size;
            if (left < size) return 0;
            if (player.loggedIn)  return size;

            // usertype field has different meanings depending on protocol version
            //  Version 7 - 0x42 for CPE supporting client, should be 0 otherwise
            //  Version 6 - should be 0
            //  Version 5 - field does not exist
            if (ProtocolVersion >= Server.VERSION_0030) {
                hasCpe = buffer[offset + 130] == 0x42 && Server.Config.EnableCPE;
            }
            
            string name   = NetUtils.ReadString(buffer, offset +  2);
            string mppass = NetUtils.ReadString(buffer, offset + 66);
            if (!player.ProcessLogin(name, mppass)) return left;

            UpdateFallbackTable();
            if (hasCpe) { SendCpeExtensions(); }
            else { player.CompleteLoginProcess(); }
            return size;
        }
        
        int HandleBlockchange(byte[] buffer, int offset, int left) {
            int size = 1 + 6 + 1 + (hasExtBlocks ? 2 : 1);
            if (left < size) return 0;
            if (!player.loggedIn) return size;

            ushort x = MemUtils.ReadU16_BE(buffer, offset + 1);
            ushort y = MemUtils.ReadU16_BE(buffer, offset + 3);
            ushort z = MemUtils.ReadU16_BE(buffer, offset + 5);

            byte action = buffer[offset + 7];
            if (action > 1) {
                player.Leave("Unknown block action!", true); return left;
            }

            BlockID held = ReadBlock(buffer, offset + 8);
            player.ProcessBlockchange(x, y, z, action, held);
            return size;
        }
        
        int HandleMovement(byte[] buffer, int offset, int left) {
            int size = 1 + 6 + 2 + (player.hasExtPositions ? 6 : 0) + (hasExtBlocks ? 2 : 1);
            if (left < size) return 0;
            if (!player.loggedIn) return size;

            int held = -1;
            if (hasHeldBlock) {
                held = ReadBlock(buffer, offset + 1);
                if (hasExtBlocks) offset++; // correct offset for position later
            }
            
            int x, y, z;
            if (player.hasExtPositions) {
                x = MemUtils.ReadI32_BE(buffer, offset + 2);
                y = MemUtils.ReadI32_BE(buffer, offset + 6);
                z = MemUtils.ReadI32_BE(buffer, offset + 10);
                offset += 6; // for yaw/pitch offset below
            } else {
                x = MemUtils.ReadI16_BE(buffer, offset + 2);
                y = MemUtils.ReadI16_BE(buffer, offset + 4);
                z = MemUtils.ReadI16_BE(buffer, offset + 6);
            }

            byte yaw   = buffer[offset + 8];
            byte pitch = buffer[offset + 9];
            player.ProcessMovement(x, y, z, yaw, pitch, held);
            return size;
        }
        
        int HandleChat(byte[] buffer, int offset, int left) {
            const int size = 1 + 1 + 64;
            if (left < size) return 0;
            if (!player.loggedIn) return size;

            // In original clasic, this field is 'player ID' and so useless
            // With LongerMessages extension, this field has been repurposed
            bool continued = hasLongerMessages && buffer[offset + 1] != 0;

            string text = NetUtils.ReadString(buffer, offset + 2);
            player.ProcessChat(text, continued);
            return size;
        }
#endregion


#region CPE processing
        public override bool Supports(string extName, int version = 1) {
            CpeExt ext = FindExtension(extName);
            return ext != null && ext.ClientVersion == version;
        }

        CpeExt FindExtension(string extName) {
            foreach (CpeExt ext in extensions) 
            {
                if (ext.Name.CaselessEq(extName)) return ext;
            }
            return null;
        }

        void SendCpeExtensions() {
            extensions = CpeExtension.GetAllEnabled();
            Send(Packet.ExtInfo((byte)(extensions.Length + 1)));
            // fix for old classicube java client, doesn't reply if only send EnvMapAppearance with version 2
            Send(Packet.ExtEntry(CpeExt.EnvMapAppearance, 1));
            
            foreach (CpeExt ext in extensions) 
            {
                Send(Packet.ExtEntry(ext.Name, ext.ServerVersion));
            }
        }

        void CheckReadAllExtensions() {
            if (extensionCount <= 0 && !finishedCpeLogin) {
                player.CompleteLoginProcess();
                finishedCpeLogin = true;
            }
        }

        int HandleExtInfo(byte[] buffer, int offset, int left) {
            const int size = 1 + 64 + 2;
            if (left < size) return 0;
            
            appName = NetUtils.ReadString(buffer, offset + 1);
            extensionCount = buffer[offset + 66];
            CheckReadAllExtensions(); // in case client supports 0 CPE packets
            return size;
        }

        int HandleExtEntry(byte[] buffer, int offset, int left) {
            const int size = 1 + 64 + 4;
            if (left < size) return 0;
            
            string extName = NetUtils.ReadString(buffer, offset + 1);
            int extVersion = MemUtils.ReadI32_BE(buffer, offset + 65);

            // TODO: Classic+ client seems to use a custom protocol
            if (extVersion == 0x03110003) {
                player.Leave("Classic+ Client is unsupported");
                return size;
            }

            AddExtension(extName, extVersion);
            extensionCount--;
            CheckReadAllExtensions();
            return size;
        }

        int HandlePlayerClicked(byte[] buffer, int offset, int left) {
            const int size = 1 + 1 + 1 + 2 + 2 + 1 + 2 + 2 + 2 + 1;
            if (left < size) return 0;
            
            MouseButton Button = (MouseButton)buffer[offset + 1];
            MouseAction Action = (MouseAction)buffer[offset + 2];
            ushort yaw    = MemUtils.ReadU16_BE(buffer, offset + 3);
            ushort pitch  = MemUtils.ReadU16_BE(buffer, offset + 5);
            byte entityID = buffer[offset + 7];
            ushort x = MemUtils.ReadU16_BE(buffer, offset + 8);
            ushort y = MemUtils.ReadU16_BE(buffer, offset + 10);
            ushort z = MemUtils.ReadU16_BE(buffer, offset + 12);
            
            TargetBlockFace face = (TargetBlockFace)buffer[offset + 14];
            if (face > TargetBlockFace.None) face = TargetBlockFace.None;
            OnPlayerClickEvent.Call(player, Button, Action, yaw, pitch, entityID, x, y, z, face);
            return size;
        }

        int HandleNotifyAction(byte[] buffer, int offset, int left)
        {
            const int size = 1 + 2 + 2; //opcode, action enum, value
            if (left < size) return 0;

            CpeExt ext = FindExtension(CpeExt.NotifyAction);
            if (ext == null || ext.ClientVersion < 2) {
                //Version 1 is broken and processed only to be ignored
                return size;
            }

            NotifyActionType type = (NotifyActionType)buffer[offset + 2];
            ushort value = MemUtils.ReadU16_BE(buffer, offset + 3);


            OnNotifyActionEvent.Call(player, NotifyAction.Create(type, value));
            return size;
        }

        int HandleNotifyPositionAction(byte[] buffer, int offset, int left)
        {
            CpeExt ext = FindExtension(CpeExt.NotifyAction);
            if (ext == null || ext.ClientVersion < 2) {
                //Version 1 is broken and processed only to be ignored
                const int v1size = 1 + 2 + 2 + 2 + 2; //Opcode, action enum, blockX, blockY, blockZ
                if (left < v1size) return 0;
                return v1size;
            }

            int size = 1 + 2 + 2 + 2 + 2; //Opcode, action enum, fShortX, fShortY, fShortZ
            if (player.hasExtPositions) size += 6; //2-byte fShort -> 4-byte fInt

            if (left < size) return 0;

            offset++; //skip over opcode
            NotifyActionType type = (NotifyActionType)MemUtils.ReadU16_BE(buffer, offset); offset += 2;

            int x, y, z;
            if (player.hasExtPositions) {
                x = MemUtils.ReadI32_BE(buffer, offset); offset += 4;
                y = MemUtils.ReadI32_BE(buffer, offset); offset += 4;
                z = MemUtils.ReadI32_BE(buffer, offset); offset += 4;
            } else {
                x = MemUtils.ReadI16_BE(buffer, offset); offset += 2;
                y = MemUtils.ReadI16_BE(buffer, offset); offset += 2;
                z = MemUtils.ReadI16_BE(buffer, offset); offset += 2;
            }

            OnNotifyActionEvent.Call(player, NotifyAction.Create(type, new Position(x, y, z)));
            return size;
        }

        int HandleTwoWayPing(byte[] buffer, int offset, int left) {
            const int size = 1 + 1 + 2;
            if (left < size) return 0;
            
            bool serverToClient = buffer[offset + 1] != 0;
            ushort data = MemUtils.ReadU16_BE(buffer, offset + 2);
            
            //player.Message("&bServerToClient? {0}, data {1}", serverToClient, data);

            if (!serverToClient) {
                // Client-> server ping, immediately send reply.
                Send(Packet.TwoWayPing(false, data));
            } else {
                Ping.UnIgnorePosition(data);
                // Server -> client ping, set time received for reply.
                Ping.Update(data);
            }
            return size;
        }

        int HandlePluginMessage(byte[] buffer, int offset, int left) {
            const int size = 1 + 1 + Packet.PluginMessageDataLength;
            if (left < size) return 0;

            byte channel = buffer[offset + 1];
            byte[] data  = new byte[Packet.PluginMessageDataLength];
            Array.Copy(buffer, offset + 2, data, 0, Packet.PluginMessageDataLength);
            OnPluginMessageReceivedEvent.Call(player, channel, data);

            return size;
        }

        void AddExtension(string extName, int version) {
            Player p   = player;
            CpeExt ext = FindExtension(extName);
            if (ext == null) return;
            ext.ClientVersion = (byte)version;
            
            if (ext.Name == CpeExt.CustomBlocks) {
                if (version == 1) Send(Packet.CustomBlockSupportLevel(1));
                hasCustomBlocks = true;

                UpdateFallbackTable();
                if (MaxRawBlock < Block.CPE_MAX_BLOCK) MaxRawBlock = Block.CPE_MAX_BLOCK;
            } else if (ext.Name == CpeExt.ChangeModel) {
                p.hasChangeModel = true;
            } else if (ext.Name == CpeExt.EmoteFix) {
                hasEmoteFix = true;
            } else if (ext.Name == CpeExt.FullCP437) {
                p.hasCP437 = true;
            } else if (ext.Name == CpeExt.ExtPlayerList) {
                p.hasExtList = true;
            } else if (ext.Name == CpeExt.BlockDefinitions) {
                hasBlockDefs = true;
                if (MaxRawBlock < 255) MaxRawBlock = 255;
            } else if (ext.Name == CpeExt.TextColors) {
                hasTextColors = true;
                SendGlobalColors();
            } else if (ext.Name == CpeExt.ExtEntityPositions) {
                p.hasExtPositions = true;
            } else if (ext.Name == CpeExt.TwoWayPing) {
                hasTwoWayPing = true;
            } else if (ext.Name == CpeExt.BulkBlockUpdate) {
                hasBulkBlockUpdate = true;
            } else if (ext.Name == CpeExt.ExtTextures) {
                hasExtTexs = true;
            } else if (ext.Name == CpeExt.HeldBlock) {
                hasHeldBlock = true;
            } else if (ext.Name == CpeExt.LongerMessages) {
                hasLongerMessages = true;
            } else if (ext.Name == CpeExt.AmpersandSupport) {
                hasAmpersand = true;
            }
            #if TEN_BIT_BLOCKS
            else if (ext.Name == CpeExt.ExtBlocks) {
                hasExtBlocks = true;

                if (ext.ClientVersion == 1 && MaxRawBlock < Block.MaxRawOld) MaxRawBlock = Block.MaxRawOld;
                if (ext.ClientVersion == 2 && MaxRawBlock < Block.MaxRaw) MaxRawBlock = Block.MaxRaw;
            }
            #endif
        }

        void SendGlobalColors() {
            for (int i = 0; i < Colors.List.Length; i++)
            {
                if (!Colors.List[i].IsModified()) continue;
                Send(Packet.SetTextColor(Colors.List[i]));
            }
        }
#endregion


#region Classic packet sending
        public override void SendTeleport(byte id, Position pos, Orientation rot) {
            // Some classic < 0.0.19 versions have issues with sending teleport packet with ID 255
            //   0.0.16a - does nothing
            //   0.0.17a - does nothing
            //   0.0.18a - works fine (https://minecraft.fandom.com/wiki/Java_Edition_Classic_0.0.18a)
            // Skins weren't implemented until 0.0.19a, so it's fine to spam send SpawnEntity packets
            //  (downside is that client's respawn position is also changed due to using SpawnEntity)
            // Unfortunately, there is no easy way to tell the difference between 0.0.17a and 0.0.18a,
            //  so this workaround still affects 0.0.18 clients even though it is unnecessary
            if (id == Entities.SelfID && ProtocolVersion < Server.VERSION_0019) {
                // TODO keep track of 'last spawn name', in case self entity name was changed by OnEntitySpawnedEvent
                SendSpawnEntity(id, player.color + player.truename, player.SkinName, pos, rot);
                return;
            }

            // NOTE: Classic clients require offseting own entity by 22 units vertically
            bool self = id == Entities.SelfID;
            if (self) pos.Y -= 22;

            SendTeleportCore(self, Packet.Teleport(id, pos, rot, player.hasExtPositions), id, pos, rot);
        }
        public override bool SendTeleport(byte id, Position pos, Orientation rot,
                                          Packet.TeleportMoveMode moveMode, bool usePos = true, bool interpolateOri = false, bool useOri = true) {
            if (!Supports(CpeExt.ExtEntityTeleport)) { return false; }

            bool absoluteSelf = (moveMode == Packet.TeleportMoveMode.AbsoluteInstant ||
                moveMode == Packet.TeleportMoveMode.AbsoluteSmooth) && id == Entities.SelfID;
            // NOTE: Classic clients require offseting own entity by 22 units vertically when using absolute location updates
            if (absoluteSelf) pos.Y -= 22;

            SendTeleportCore(absoluteSelf, Packet.TeleportExt(id, usePos, moveMode, useOri, interpolateOri, pos, rot, player.hasExtPositions), id, pos, rot);
            return true;
        }

        void SendTeleportCore(bool absoluteSelf, byte[] packet, byte id, Position pos, Orientation rot) {
            if (!absoluteSelf || !hasTwoWayPing) {
                Send(packet);
                return;
            }

            byte[] pingPacket = Packet.TwoWayPing(true, Ping.NextTwoWayPingData(true));

            byte[] merged = new byte[packet.Length + pingPacket.Length];
            Buffer.BlockCopy(packet,     0, merged,             0, packet.Length);
            Buffer.BlockCopy(pingPacket, 0, merged, packet.Length, pingPacket.Length);

            Send(merged);
            // This shouldn't be called -- checking blocks can trigger other teleports leading to a stack overflow
            // Update server-side position and check MB/portals/zones
            // player.ProcessMovementCore(pos, rot.RotY, rot.HeadX, false);
        }

        public override void SendRemoveEntity(byte id) {
            Send(Packet.RemoveEntity(id));
        }

        public override void SendChat(string message) {
            int bufferLen;
            // See comment in CleanupColors
            char[] buffer = LineWrapper.CleanupColors(message, out bufferLen,
                                                      hasAmpersand || hasTextColors, hasTextColors);
            List<string> lines = LineWrapper.Wordwrap(buffer, bufferLen, hasEmoteFix);

            // Need to combine chat line packets into one Send call, so that
            // multi-line messages from multiple threads don't interleave
            for (int i = 0; i < lines.Count;) 
            {
                // Send buffer max size is 4096 bytes
                // Divide by 66 (size of chat packet) gives ~62 lines
                int count   = Math.Min(62, lines.Count - i);
                byte[] data = new byte[count * 66];
                
                for (int j = 0; j < count; i++, j++) 
                {
                    Packet.WriteMessage(lines[i], 0, player.hasCP437, data, j * 66);
                }
                Send(data);
            }
        }

        public override void SendMessage(CpeMessageType type, string message) {
            message = CleanupColors(message);
            Send(Packet.Message(message, type, player.hasCP437));
        }
        
        public override void SendKick(string reason, bool sync) {
            reason = CleanupColors(reason);
            byte[] buffer = Packet.Kick(reason, player.hasCP437);
            socket.Send(buffer, sync ? SendFlags.Synchronous : SendFlags.None);
        }

        public override bool SendSetUserType(byte type) {
            // this packet doesn't exist before protocol version 7
            if (ProtocolVersion < Server.VERSION_0030) return false;

            Send(Packet.UserType(type));
            return true;
        }
        #endregion


#region CPE packet sending
        public override void SendAddTabEntry(byte id, string name, string nick, string group, byte groupRank) {
            nick  = CleanupColors(nick);
            group = CleanupColors(group);
            Send(Packet.ExtAddPlayerName(id, name, nick, group, groupRank, player.hasCP437));
        }

        public override void SendRemoveTabEntry(byte id) {
            Send(Packet.ExtRemovePlayerName(id));
        }
        
        public override bool SendSetReach(float reach) {
            if (!Supports(CpeExt.ClickDistance)) return false;

            Send(Packet.ClickDistance((short)(reach * 32)));
            return true;
        }

        public override bool SendHoldThis(BlockID block, bool locked) {
            if (!hasHeldBlock) return false;

            BlockID raw = ConvertBlock(block);
            Send(Packet.HoldThis(raw, locked, hasExtBlocks));
            return true;
        }

        public override bool SendSetEnvColor(byte type, string hex) {
            if (!Supports(CpeExt.EnvColors)) return false;

            ColorDesc c;
            if (Colors.TryParseHex(hex, out c)) {
                Send(Packet.EnvColor(type, c.R, c.G, c.B));
            } else {
                Send(Packet.EnvColor(type, -1, -1, -1));
            }
            return true;
        }

        public override bool SendChangeModel(byte id, string model) {
            if (!player.hasChangeModel) return false;
            BlockID raw;
            
            if (BlockID.TryParse(model, out raw) && raw > MaxRawBlock) {
                BlockID block = Block.FromRaw(raw);
                if (block >= Block.SUPPORTED_COUNT) {
                    model = "humanoid"; // invalid block ids
                } else {
                    model = ConvertBlock(block).ToString();
                }                
            }
            
            Send(Packet.ChangeModel(id, model, player.hasCP437));
            return true;
        }
        
        public override bool SendEntityProperty(byte id, EntityProp prop, int value) {
            if (!Supports(CpeExt.EntityProperty)) return false;

            Send(Packet.EntityProperty(id, prop, value));
            return true;
        }

        public override bool SendSetWeather(byte weather) {
            if (!Supports(CpeExt.EnvWeatherType)) return false;

            Send(Packet.EnvWeatherType(weather));
            return true;
        }

        public override bool SendSetTextColor(ColorDesc color) {
            if (!hasTextColors) return false;

            Send(Packet.SetTextColor(color));
            return true;
        }

        public override bool SendDefineBlock(BlockDefinition def) {
            if (!hasBlockDefs || def.RawID > MaxRawBlock) return false;
            byte[] packet;

            if (Supports(CpeExt.BlockDefinitionsExt, 2) && def.Shape != 0) {
                packet = Packet.DefineBlockExt(def, true, player.hasCP437, hasExtBlocks, hasExtTexs);
            } else if (Supports(CpeExt.BlockDefinitionsExt) && def.Shape != 0) {
                packet = Packet.DefineBlockExt(def, false, player.hasCP437, hasExtBlocks, hasExtTexs);
            } else {
                packet = Packet.DefineBlock(def, player.hasCP437, hasExtBlocks, hasExtTexs);
            }

            Send(packet);
            return true;
        }

        public override bool SendUndefineBlock(BlockDefinition def) {
            if (!hasBlockDefs || def.RawID > MaxRawBlock) return false;

            Send(Packet.UndefineBlock(def, hasExtBlocks));
            return true;
        }
        
        public override bool SendAddSelection(byte id, string label, Vec3U16 p1, Vec3U16 p2, ColorDesc color) {
            if (!Supports(CpeExt.SelectionCuboid)) return false;
            
            Send(Packet.MakeSelection(id, label, p1, p2, 
                                      color.R, color.G, color.B, color.A, player.hasCP437));
            return true;
        }
        
        public override bool SendRemoveSelection(byte id) {
            if (!Supports(CpeExt.SelectionCuboid)) return false;
            
            Send(Packet.DeleteSelection(id));
            return true;
        }

        public override bool SendCinematicGui(CinematicGui gui) {
            if (!Supports(CpeExt.CinematicGui)) return false;
            float barSize = gui.barSize;
            barSize = Math.Max(0, Math.Min(1, barSize));
            Send(Packet.SetCinematicGui(
                gui.hideCrosshair, gui.hideHand, gui.hideHotbar,
                gui.barColor.R, gui.barColor.G, gui.barColor.B, gui.barColor.A,
                (ushort)(barSize * ushort.MaxValue)));
            return true;
        }

        public override bool SendToggleBlockList(bool open)
        {
            if (!Supports(CpeExt.ToggleBlockList)) return false;

            Send(Packet.ToggleBlockList(open));
            return true;
        }
        #endregion


        #region Higher level sending
        public override void SendMotd(string motd) {
            motd = CleanupColors(motd);
            Send(Packet.Motd(player, motd));
            
            if (!Supports(CpeExt.HackControl)) return;
            Send(Hacks.MakeHackControl(player, motd));
        }

        public override void SendPing() {
            if (hasTwoWayPing) {
                Send(Packet.TwoWayPing(true, Ping.NextTwoWayPingData()));
            } else {
                Send(Packet.Ping());
            }
        }

        public override void SendSetSpawnpoint(Position pos, Orientation rot) {
            if (Supports(CpeExt.SetSpawnpoint)) {
                Send(Packet.SetSpawnpoint(pos, rot, player.hasExtPositions));
            } else {
                // TODO respawn self directly instead of using Entities.Spawn
                Entities.Spawn(player, player, pos, rot);
            }
        }

        public override void SendSpawnEntity(byte id, string name, string skin, Position pos, Orientation rot) {
            name = CleanupColors(name);
            bool self = id == Entities.SelfID;
            // NOTE: Classic clients require offseting own entity by 22 units vertically
            if (self) pos.Y -= 22;

            // SpawnEntity for self ID behaves differently in Classic 0.0.16a
            //  - yaw and pitch fields are swapped
            //  - pitch is inverted
            // (other entities do NOT require this adjustment however)
            if (self && ProtocolVersion <= Server.VERSION_0016) {
                byte temp = rot.HeadX;
                rot.HeadX = rot.RotY;
                rot.RotY  = (byte)(256 - temp);
            }

            byte[] packet;
            if (Supports(CpeExt.ExtPlayerList, 2)) {
                packet = Packet.ExtAddEntity2(id, skin, name, pos, rot, player.hasCP437, player.hasExtPositions);
            } else if (player.hasExtList) {
                byte[] addEntity = Packet.ExtAddEntity(id, skin, name, player.hasCP437);
                byte[] teleport  = Packet.Teleport(id, pos, rot, player.hasExtPositions);
                packet = new byte[addEntity.Length + teleport.Length];
                Buffer.BlockCopy(addEntity, 0, packet,                0, addEntity.Length);
                Buffer.BlockCopy(teleport,  0, packet, addEntity.Length,  teleport.Length);
            } else {
                packet = Packet.AddEntity(id, name, pos, rot, player.hasCP437, player.hasExtPositions);
            }
            SendTeleportCore(self, packet, id, pos, rot);
        }

        public override void SendLevel(Level prev, Level level) {
            int volume = level.blocks.Length;
            if (Supports(CpeExt.FastMap)) {
                Send(Packet.LevelInitaliseExt(volume));
            } else {
                Send(Packet.LevelInitalise());
            }
            
            if (hasBlockDefs) {
                if (prev != null && prev != level) {
                    RemoveOldLevelCustomBlocks(prev);
                }
                BlockDefinition.SendLevelCustomBlocks(player);
                
                if (Supports(CpeExt.InventoryOrder)) {
                    BlockDefinition.SendLevelInventoryOrder(player);
                }
            }

            LevelChunkStream.SendLevel(this, level, volume);
            
            // Force players to read the MOTD (clamped to 3 seconds at most)
            if (level.Config.LoadDelay > 0)
                Thread.Sleep(level.Config.LoadDelay);
            
            Send(Packet.LevelFinalise(level.Width, level.Height, level.Length));
        }

        void RemoveOldLevelCustomBlocks(Level oldLevel) {
            BlockDefinition[] defs = oldLevel.CustomBlockDefs;
            for (int i = 0; i < defs.Length; i++)
            {
                BlockDefinition def = defs[i];
                if (def == BlockDefinition.GlobalDefs[i] || def == null) continue;

                SendUndefineBlock(def);
            }
        }
#endregion

                
        public override void SendBlockchange(ushort x, ushort y, ushort z, BlockID block) {
            byte[] buffer = new byte[hasExtBlocks ? 9 : 8];
            buffer[0] = Opcode.SetBlock;
            NetUtils.WriteU16(x, buffer, 1);
            NetUtils.WriteU16(y, buffer, 3);
            NetUtils.WriteU16(z, buffer, 5);
            
            BlockID raw = ConvertBlock(block);
            NetUtils.WriteBlock(raw, buffer, 7, hasExtBlocks);
            socket.Send(buffer, SendFlags.LowPriority);
        }

        public override byte[] MakeBulkBlockchange(BufferedBlockSender buffer) {
            return buffer.MakeLimited(fallback);
        }
        
        void UpdateFallbackTable() {
            for (byte b = 0; b <= Block.CPE_MAX_BLOCK; b++)
            {
                fallback[b] = hasCustomBlocks ? b : Block.ConvertClassic(b, ProtocolVersion);
            }
        }


        string CleanupColors(string value) {
            // Although ClassiCube in classic mode supports invalid colours,
            //  the original vanilla client crashes with invalid colour codes
            // Since it's impossible to identify which client is being used,
            //  just remove the ampersands to be on the safe side
            //  when text colours extension is not supported
            return LineWrapper.CleanupColors(value, hasAmpersand || hasTextColors, hasTextColors);
        }

        public override string ClientName() {
            if (!string.IsNullOrEmpty(appName)) return appName;
            byte version = ProtocolVersion;
                  
            if (version == Server.VERSION_0016) return "Classic 0.0.16";
            if (version == Server.VERSION_0017) return "Classic 0.0.17-0.0.18";
            if (version == Server.VERSION_0019) return "Classic 0.0.19";
            if (version == Server.VERSION_0020) return "Classic 0.0.20-0.0.23";
            
            // Might really be Classicube in Classic Mode, Charged Miners, etc though
            return "Classic 0.28-0.30";
        }

        public override unsafe byte* GetPositionPacket(byte* ptr, byte id, bool srcExtPos, bool extPos,
                                                    Position pos, Position oldPos, Orientation rot, Orientation oldRot) {
            Position delta = GetDelta(pos, oldPos, srcExtPos);
            bool posChanged = delta.X != 0 || delta.Y != 0 || delta.Z != 0;
            bool oriChanged = rot.RotY != oldRot.RotY || rot.HeadX != oldRot.HeadX;
            bool absPosUpdate = Math.Abs(delta.X) > 32 || Math.Abs(delta.Y) > 32 || Math.Abs(delta.Z) > 32;

            if (absPosUpdate) {
                *ptr = Opcode.EntityTeleport; ptr++;
                *ptr = id; ptr++;

                if (extPos) {
                    ptr = WriteI32(ptr, pos.X);
                    ptr = WriteI32(ptr, pos.Y);
                    ptr = WriteI32(ptr, pos.Z);
                } else {
                    ptr = WriteI16(ptr, (short)pos.X);
                    ptr = WriteI16(ptr, (short)pos.Y);
                    ptr = WriteI16(ptr, (short)pos.Z);
                }
            } else if (posChanged) {
                byte opcode = oriChanged ? Opcode.RelPosAndOrientationUpdate : Opcode.RelPosUpdate;
                *ptr = opcode; ptr++;
                *ptr = id; ptr++;

                *ptr = (byte)(delta.X); ptr++;
                *ptr = (byte)(delta.Y); ptr++;
                *ptr = (byte)(delta.Z); ptr++;
            } else if (oriChanged) {
                *ptr = Opcode.OrientationUpdate; ptr++;
                *ptr = id; ptr++;
            }

            if (absPosUpdate || oriChanged) {
                *ptr = rot.RotY; ptr++;
                *ptr = rot.HeadX; ptr++;
            }
            return ptr;
        }

        unsafe static byte* WriteI32(byte* ptr, int value) {
            *ptr = (byte)(value >> 24); ptr++; *ptr = (byte)(value >> 16); ptr++;
            *ptr = (byte)(value >>  8); ptr++; *ptr = (byte)value;         ptr++;
            return ptr;
        }

        unsafe static byte* WriteI16(byte* ptr, short value) {
            *ptr = (byte)(value >> 8); ptr++; *ptr = (byte)value; ptr++;
            return ptr;
        }

        static Position GetDelta(Position pos, Position old, bool extPositions) {
            Position delta = new Position(pos.X - old.X, pos.Y - old.Y, pos.Z - old.Z);
            if (extPositions) return delta;

            delta.X = (short)delta.X; delta.Y = (short)delta.Y; delta.Z = (short)delta.Z;
            return delta;
        }

    }
}
