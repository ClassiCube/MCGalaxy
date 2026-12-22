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
using System.Collections.Generic;
using System.Text;
using MCGalaxy.Commands;

namespace MCGalaxy 
{    
    /// <summary> Encapuslates access permissions (visit or build) for a level/zone. </summary>
    public abstract class AccessController 
    {        
        public abstract LevelPermission Min { get; set; }
        public abstract LevelPermission Max { get; set; }
        /// <summary> List of players who are always allowed to access. </summary>
        public abstract List<string> Whitelisted { get; }
        /// <summary> List of players who are never allowd to access. </summary>
        public abstract List<string> Blacklisted { get; }
        
        protected abstract string ColoredName { get; }
        protected abstract string Action { get; }
        protected abstract string ActionIng { get; }
        protected abstract string Type { get; }
        protected abstract string MaxCmd { get; }
        
        
        /// <summary> Replaces this instance's access permissions 
        /// with a copy of the source's access permissions </summary>
        public void CloneAccess(AccessController source)  {
            Min = source.Min;
            Max = source.Max;
            // TODO this sould be atomic
            Whitelisted.Clear(); Whitelisted.AddRange(source.Whitelisted);
            Blacklisted.Clear(); Blacklisted.AddRange(source.Blacklisted);
        }

        public bool CheckAllowed(Player p) {
            AccessResult access = Check(p.name, p.Rank);
            return access == AccessResult.Accepted || access == AccessResult.Whitelisted;
        }
        
        public AccessResult Check(string name, LevelPermission rank) {
            if (Blacklisted.CaselessContains(name)) return AccessResult.Blacklisted;
            if (Whitelisted.CaselessContains(name)) return AccessResult.Whitelisted;
            
            if (rank < Min) return AccessResult.BelowMinRank;
            if (rank > Max && MaxCmd != null && !CommandExtraPerms.Find(MaxCmd, 1).UsableBy(rank)) {
                return AccessResult.AboveMaxRank;
            }
            return AccessResult.Accepted;
        }
        
        public bool CheckDetailed(Player p) { return CheckDetailed(p, p.Rank); }
        public bool CheckDetailed(Player p, LevelPermission plRank) {
            AccessResult access = Check(p.name, plRank);
            if (access == AccessResult.Accepted) return true;
            if (access == AccessResult.Whitelisted) return true;
            
            if (access == AccessResult.Blacklisted) {
                p.Message("You are blacklisted from {0} {1}", ActionIng, ColoredName);
                return false;
            }
            
            string whitelist = "";
            if (Whitelisted.Count > 0) {
                whitelist = "(and " + Whitelisted.Join(pl => p.FormatNick(pl)) + "&S) ";
            }
            
            if (access == AccessResult.BelowMinRank) {
                p.Message("Only {2}&S+ {3}may {0} {1}",
                               Action, ColoredName, Group.GetColoredName(Min), whitelist);
            } else if (access == AccessResult.AboveMaxRank) {
                p.Message("Only {2} &Sand below {3}may {0} {1}",
                               Action, ColoredName, Group.GetColoredName(Max), whitelist);
            }
            return false;
        }
        
        public virtual bool CheckAction(Player p, LevelPermission plRank, string action) {
            if (p.IsConsole || CheckDetailed(p, plRank)) return true;
            
            p.Message("Hence, you cannot {0}.", action);
            return false;
        }
        
        /// <summary>
        /// For binary compatibility with plugins
        /// </summary>
        public void Describe(Player p, StringBuilder perms) {
            Describe(p, perms, false);
        }

        const int DESCRIBE_LIMIT = 5;
        /// <summary>
        /// Returns true if shortening occured (more than <see cref="DESCRIBE_LIMIT"/> in a list)
        /// </summary>
        public bool Describe(Player p, StringBuilder perms, bool shorten) {
            perms.Append(Group.GetColoredName(Min) + "&S+");
            if (Max < LevelPermission.Owner) {
                perms.Append(" up to " + Group.GetColoredName(Max));
            }
            
            bool shortened = false;
            DescribeList(p, perms, Whitelisted, ", {0}", shorten, ref shortened);

            if (Blacklisted.Count == 0) return shortened;
            perms.Append(" &S(except ");
            DescribeList(p, perms, Blacklisted, "{0}, ", shorten, ref shortened);
            //Remove the comma and space
            perms.Remove(perms.Length - 2, 2);

            perms.Append("&S)");
            return shortened;
        }
        static void DescribeList(Player p, StringBuilder perms, List<string> list, string format, bool shorten, ref bool shortened) {
            
            int displayCount = list.Count;
            if (shorten && list.Count > DESCRIBE_LIMIT) displayCount = DESCRIBE_LIMIT;
            for (int i = 0; i < displayCount; i++) {
                string name = list[i];
                perms.Append(String.Format(format, p.FormatNick(name)));
            }
            if (list.Count > displayCount) {
                shortened = true;
                //perms.Append(" &Sand " + (list.Count - displayCount) + " more");
                perms.Append(String.Format(format, "&Sand " + (list.Count - displayCount) + " more"));
            }
        }
        

        public bool SetMin(Player p, LevelPermission plRank, Level lvl, Group grp) {
            if (!CheckAction(p, plRank, "change the min " + Type + " rank")) return false;
            if (!CanSetMinRank(p, plRank, grp.Permission)) return false;
            
            Min = grp.Permission;
            OnPermissionChanged(p, lvl, grp, "Min ");
            return true;
        }

        public bool SetMax(Player p, LevelPermission plRank, Level lvl, Group grp) {
            if (!CheckAction(p, plRank, "change the max " + Type + " rank")) return false;
            if (!CanSetMaxRank(p, plRank, grp.Permission)) return false;

            Max = grp.Permission;
            OnPermissionChanged(p, lvl, grp, "Max ");
            return true;
        }

        public bool Whitelist(Player p, LevelPermission plRank, Level lvl, string target) {
            if (!CheckAction(p, plRank, "modify the " + Type + " whitelist")) return false;
            if (!CanWhitelist(p, plRank, target)) return false;
            
            if (Whitelisted.CaselessContains(target)) {
                p.Message("{0} &Sis already whitelisted.", p.FormatNick(target));
                return true;
            }
            
            bool removed = true;
            if (!Blacklisted.CaselessRemove(target)) {
                Whitelisted.Add(target);
                removed = false;
            }
            OnListChanged(p, lvl, target, true, removed);
            return true;
        }
        
        public bool Blacklist(Player p, LevelPermission plRank, Level lvl, string target) {
            if (!CheckAction(p, plRank, "modify the " + Type + " blacklist")) return false;
            if (!CanBlacklist(p, plRank, target)) return false;
            
            if (Blacklisted.CaselessContains(target)) {
                p.Message("{0} &Sis already blacklisted.", p.FormatNick(target));
                return true;
            }
            
            bool removed = true;
            if (!Whitelisted.CaselessRemove(target)) {
                Blacklisted.Add(target);
                removed = false;
            }
            OnListChanged(p, lvl, target, false, removed);
            return true;
        }


        public void OnPermissionChanged(Player p, Level lvl, Group grp, string type) {
            string msg = type + Type + " rank changed to " + grp.ColoredName;
            ApplyChanges(p, lvl, msg);
        }
        
        public void OnListChanged(Player p, Level lvl, string name, bool whitelist, bool removedFromOpposite) {
            string msg = p.FormatNick(name);
            if (removedFromOpposite) {
                msg += " &Swas removed from the " + Type + (whitelist ? " blacklist" : " whitelist");
            } else {
                msg += " &Swas " + Type + (whitelist ? " whitelisted" : " blacklisted");
            }
            ApplyChanges(p, lvl, msg);
        }
        
        protected abstract void ApplyChanges(Player p, Level lvl, string msg);
        
        
        protected virtual bool CanSetMinRank(Player p, LevelPermission plRank, LevelPermission perm) {
            if (perm <= plRank) return true;
            
            p.Message("&WYou cannot change the min {0} rank of {1} &Wto a rank higher than yours.",
                      Type, ColoredName);
            return false;
        }
        
        protected virtual bool CanSetMaxRank(Player p, LevelPermission plRank, LevelPermission perm) {
            if (perm <= plRank || perm == LevelPermission.Nobody) return true;
            
            p.Message("&WYou cannot change the max {0} rank of {1} &Wto a rank higher than yours.",
                      Type, ColoredName);
            return false;
        }
        
        protected virtual bool CanWhitelist(Player p, LevelPermission plRank, string name) {
            Group group = PlayerInfo.GetGroup(name);
            if (group.Permission <= plRank) return true;
            
            if (Check(name, group.Permission) == AccessResult.Blacklisted) {
                p.Message("{0} &Sis blacklisted from {1} {2}&S.",
                          p.FormatNick(name), ActionIng, ColoredName);
                return false;
            }
            return true;
        }
        
        protected virtual bool CanBlacklist(Player p, LevelPermission plRank, string name) {
            Group group = PlayerInfo.GetGroup(name);
            if (group.Permission <= plRank) return true;
            
            p.Message("&WYou cannot blacklist players of a higher rank.");
            return false;
        }
    }
    
    /// <summary> Encapuslates access permissions (visit or build) for a level. </summary>
    public abstract class LevelAccessController : AccessController 
    {
        protected readonly LevelConfig cfg;
        readonly string lvlName;
        readonly bool isVisit;
        
        public LevelAccessController(LevelConfig cfg, string levelName, bool isVisit) {
            this.cfg = cfg;
            this.lvlName = levelName;
            this.isVisit = isVisit;
        }
        
        protected override string ColoredName { get { return cfg.Color + lvlName; } }
        
        protected override void ApplyChanges(Player p, Level lvl, string msg) {
            Update(lvl);
            Logger.Log(LogType.UserActivity, "{0} &Son {1}", msg, lvlName);            
            if (lvl != null) lvl.Message(Chat.LocalPrefix + msg);
            
            if (p != Player.Console && p.level != lvl) {
                p.Message("{0} &Son {1} &Sby you.", msg, ColoredName);
            }
        }
        
        void Update(Level lvl) {
            cfg.SaveFor(lvlName);
            if (lvl == null) return;
            if (isVisit && lvl == Server.mainLevel) return;
            Player[] players = PlayerInfo.Online.Items;
            
            foreach (Player p in players) 
            {
                if (p.level != lvl) continue;
                bool allowed = CheckAllowed(p);
                
                if (!isVisit) {
                    p.AllowBuild = allowed;
                } else if (!allowed) {
                    p.Message("&WNo longer allowed to visit &S{0}", ColoredName);
                    PlayerActions.ChangeMap(p, Server.mainLevel);
                }
            }
        }
        
        
        bool IsRealmOwner(Player p) {
            return LevelInfo.IsRealmOwner(lvlName, cfg, p.name);
        }
        
        public override bool CheckAction(Player p, LevelPermission plRank, string action) {
            return IsRealmOwner(p) || base.CheckAction(p, plRank, action);
        }
        
        protected override bool CanSetMinRank(Player p, LevelPermission plRank, LevelPermission perm) {
            return IsRealmOwner(p) || base.CanSetMinRank(p, plRank, perm);
        }
        
        protected override bool CanSetMaxRank(Player p, LevelPermission plRank, LevelPermission perm) {
            return IsRealmOwner(p) || base.CanSetMaxRank(p, plRank, perm);
        }
        
        protected override bool CanWhitelist(Player p, LevelPermission plRank, string name) {
            return IsRealmOwner(p) || base.CanWhitelist(p, plRank, name);
        }
        
        protected override bool CanBlacklist(Player p, LevelPermission plRank, string name) {
            return IsRealmOwner(p) || base.CanBlacklist(p, plRank, name);
        }
    }
    
    /// <summary> Encapuslates visit access permissions (visit or build) for a level. </summary>
    public sealed class LevelVisitAccessController : LevelAccessController 
    {
        public LevelVisitAccessController(LevelConfig cfg, string levelName) 
            : base(cfg, levelName, true) { }

        public override LevelPermission Min {
            get { return cfg.VisitMin; } set { cfg.VisitMin = value; }
        }
        public override LevelPermission Max {
            get { return cfg.VisitMax; } set { cfg.VisitMax = value; }
        }

        public override List<string> Whitelisted { get { return cfg.VisitWhitelist; } }
        public override List<string> Blacklisted { get { return cfg.VisitBlacklist; } }
        
        protected override string Action { get { return "go to"; } }
        protected override string ActionIng { get { return "going to"; } }
        protected override string Type { get { return "visit"; } }
        protected override string MaxCmd { get { return "PerVisit"; } }
    }
    
    /// <summary> Encapuslates build access permissions for a level. </summary>
    public sealed class LevelBuildAccessController : LevelAccessController 
    {
        public LevelBuildAccessController(LevelConfig cfg, string levelName) 
            : base(cfg, levelName, false) { }

        public override LevelPermission Min {
            get { return cfg.BuildMin; } set { cfg.BuildMin = value; }
        }
        public override LevelPermission Max {
            get { return cfg.BuildMax; } set { cfg.BuildMax = value; }
        }

        public override List<string> Whitelisted { get { return cfg.BuildWhitelist; } }
        public override List<string> Blacklisted { get { return cfg.BuildBlacklist; } }
        
        protected override string Action { get { return "build in"; } }
        protected override string ActionIng { get { return "building in"; } }
        protected override string Type { get { return "build"; } }
        protected override string MaxCmd { get { return "PerBuild"; } }
    }
    
    public enum AccessResult {        
        /// <summary> The player is whitelisted and always allowed. </summary>
        Whitelisted,        
        /// <summary> The player is blacklisted and never allowed. </summary>
        Blacklisted,       
        /// <summary> The player is allowed (by their rank) </summary>
        Accepted,        
        /// <summary> The player's rank is below the minimum rank allowed. </summary>
        BelowMinRank,       
        /// <summary> The player's rank is above the maximum rank allowed. </summary>
        AboveMaxRank,
    }
}