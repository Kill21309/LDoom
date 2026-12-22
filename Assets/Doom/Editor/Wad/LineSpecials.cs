using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using UnityEngine;

namespace DoomEtmr.Editor.Wad
{
    /// <summary>What a line special does to its target sectors.</summary>
    public enum SpecialKind
    {
        None,
        DoorRaise,      // open, wait, close again
        DoorOpen,       // open and stay
        DoorClose,      // close and stay
        FloorRaise,
        FloorLower,
        CeilingRaise,
        CeilingLower,
        Lift,           // lower, wait, rise back
        Exit
    }

    /// <summary>How the player sets a special off.</summary>
    public enum TriggerKind { None, Use, Walk, Gun }

    /// <summary>
    /// Where a moving plane ends up. Resolved to a concrete height at bake time
    /// by looking at the sectors surrounding the target, exactly as the original
    /// does when the action fires.
    /// </summary>
    public enum HeightTarget
    {
        None,
        LowestNeighbourFloor,
        HighestNeighbourFloor,
        NextHigherFloor,
        EightAboveHighestFloor,
        LowestNeighbourCeiling,        // floor rising to meet the lowest ceiling
        EightBelowLowestCeiling,
        HighestNeighbourCeiling,
        OwnFloor,                      // ceiling coming down to the floor
        EightAboveOwnFloor,
        DoorOpenHeight,                // lowest neighbouring ceiling less 4
        FloorPlus24,
        FloorPlus32
    }

    public enum KeyKind { None, Blue, Yellow, Red }

    /// <summary>One row of the special table.</summary>
    public struct SpecialDef
    {
        public SpecialKind Kind;
        public TriggerKind Trigger;
        public bool Repeatable;
        /// <summary>
        /// True for the D-type specials, which ignore the tag and act on the
        /// sector behind the line the player is standing at.
        /// </summary>
        public bool Manual;
        public HeightTarget Target;
        /// <summary>Map units per tic.</summary>
        public float Speed;
        /// <summary>Tics to hold before returning, for raise-and-close actions.</summary>
        public int Wait;
        public KeyKind Key;

        public bool IsValid { get { return Kind != SpecialKind.None; } }
    }

    /// <summary>A sector plane that has to move, and the range it moves through.</summary>
    public sealed class MoverSector
    {
        public int SectorIndex;
        public bool MovesFloor;
        public bool MovesCeiling;

        public int MinFloor, MaxFloor;
        public int MinCeiling, MaxCeiling;

        public int StartFloor, StartCeiling;

        /// <summary>
        /// Horizontal extent of the sector, in map units. The runtime uses it to
        /// tell whether the player is standing on this plane, because a
        /// CharacterController does not ride a moving collider on its own.
        /// </summary>
        public int MinX, MinY, MaxX, MaxY;

        /// <summary>Names used for the generated GameObjects and in the Lua data.</summary>
        public string FloorObject { get { return "F" + SectorIndex; } }
        public string CeilingObject { get { return "C" + SectorIndex; } }
    }

    /// <summary>One target plane of one action, with its destination height.</summary>
    public struct ActionTarget
    {
        public int SectorIndex;
        public bool IsCeiling;
        /// <summary>Height the plane travels to when the action fires.</summary>
        public int Destination;
        /// <summary>Height it comes back to, for doors and lifts.</summary>
        public int Return;
    }

    /// <summary>An activatable line with everything the runtime needs.</summary>
    public sealed class ActionLine
    {
        public int LineIndex;
        public Vector2 A, B;
        public SpecialDef Def;
        public int Tag;
        public readonly List<ActionTarget> Targets = new List<ActionTarget>();
    }

    /// <summary>
    /// A wall texture that flips to its "pressed" partner when the
    /// line fires. The wall is baked as its own object carrying two
    /// materials: the off texture renders, the on texture rides on an
    /// empty second submesh so the runtime can reach it through the
    /// renderer's material array.
    /// </summary>
    public sealed class SwitchWall
    {
        public int LineIndex;
        public string OffTexture;
        public string OnTexture;
    }

    /// <summary>
    /// Static analysis of a map's line specials.
    ///
    /// Doom decides destination heights when an action fires, by inspecting the
    /// sectors around the target. Nothing else in this port changes those
    /// surroundings, so the same numbers can be worked out once at bake time and
    /// the runtime is left with plain "move this plane from a to b".
    /// </summary>
    public sealed class LevelActions
    {
        private DoomMap _map;
        private List<int>[] _neighbours;

        public readonly List<ActionLine> Lines = new List<ActionLine>();
        public readonly Dictionary<int, MoverSector> Movers = new Dictionary<int, MoverSector>();

        /// <summary>Switch walls, filled in by the geometry pass.</summary>
        public readonly List<SwitchWall> Switches = new List<SwitchWall>();

        /// <summary>
        /// Extra LEVEL.* fields appended verbatim by EmitLua before the chunk
        /// returns. The baker fills this with things and damage sectors, which
        /// it knows about but this class does not.
        /// </summary>
        public string ExtraLua;

        // Counters for the bake report.
        public int SkippedUnknownSpecial;
        public int SkippedNoTarget;
        public readonly Dictionary<int, int> UnknownSpecials = new Dictionary<int, int>();

        public void Build(DoomMap map)
        {
            _map = map;
            BuildNeighbours();

            for (int i = 0; i < map.Linedefs.Length; i++)
            {
                var ld = map.Linedefs[i];
                if (ld.Special == 0) continue;

                var def = LineSpecials.Lookup(ld.Special);
                if (!def.IsValid)
                {
                    SkippedUnknownSpecial++;
                    int n;
                    UnknownSpecials.TryGetValue(ld.Special, out n);
                    UnknownSpecials[ld.Special] = n + 1;
                    continue;
                }

                var line = new ActionLine
                {
                    LineIndex = i,
                    A = new Vector2(map.Vertices[ld.StartVertex].X, map.Vertices[ld.StartVertex].Y),
                    B = new Vector2(map.Vertices[ld.EndVertex].X, map.Vertices[ld.EndVertex].Y),
                    Def = def,
                    Tag = ld.Tag
                };

                if (def.Kind == SpecialKind.Exit)
                {
                    Lines.Add(line);
                    continue;
                }

                CollectTargets(line, ld, def);

                if (line.Targets.Count == 0) { SkippedNoTarget++; continue; }
                Lines.Add(line);
            }

            // Doors and lifts start closed or raised, so the resting height is
            // whatever the map ships with.
            foreach (var m in Movers.Values)
            {
                m.StartFloor = _map.Sectors[m.SectorIndex].FloorHeight;
                m.StartCeiling = _map.Sectors[m.SectorIndex].CeilingHeight;
                ComputeSectorExtent(m);
            }
        }

        /// <summary>
        /// Horizontal bounding box of a sector, taken from the vertices of every
        /// linedef that touches it. The runtime needs it to decide whether the
        /// player is standing on a moving floor.
        /// </summary>
        private void ComputeSectorExtent(MoverSector mover)
        {
            int minX = int.MaxValue, minY = int.MaxValue;
            int maxX = int.MinValue, maxY = int.MinValue;

            for (int i = 0; i < _map.Linedefs.Length; i++)
            {
                var ld = _map.Linedefs[i];

                bool touches = false;
                if (ld.HasRight && _map.Sidedefs[ld.RightSidedef].Sector == mover.SectorIndex)
                    touches = true;
                if (ld.HasLeft && _map.Sidedefs[ld.LeftSidedef].Sector == mover.SectorIndex)
                    touches = true;
                if (!touches) continue;

                var a = _map.Vertices[ld.StartVertex];
                var b = _map.Vertices[ld.EndVertex];

                if (a.X < minX) minX = a.X;
                if (a.X > maxX) maxX = a.X;
                if (a.Y < minY) minY = a.Y;
                if (a.Y > maxY) maxY = a.Y;

                if (b.X < minX) minX = b.X;
                if (b.X > maxX) maxX = b.X;
                if (b.Y < minY) minY = b.Y;
                if (b.Y > maxY) maxY = b.Y;
            }

            if (minX == int.MaxValue) { minX = minY = maxX = maxY = 0; }

            mover.MinX = minX; mover.MinY = minY;
            mover.MaxX = maxX; mover.MaxY = maxY;
        }

        // ------------------------------------------------------------- targets

        private void CollectTargets(ActionLine line, DoomLinedef ld, SpecialDef def)
        {
            if (def.Manual)
            {
                // The player stands on the front side, so the door is behind.
                if (!ld.HasLeft) return;
                int sector = _map.Sidedefs[ld.LeftSidedef].Sector;
                AddTarget(line, sector, def);
                return;
            }

            if (ld.Tag == 0) return;    // tagged action with no tag hits nothing

            for (int s = 0; s < _map.Sectors.Length; s++)
                if (_map.Sectors[s].Tag == ld.Tag)
                    AddTarget(line, s, def);
        }

        private void AddTarget(ActionLine line, int sectorIndex, SpecialDef def)
        {
            if (sectorIndex < 0 || sectorIndex >= _map.Sectors.Length) return;

            var sector = _map.Sectors[sectorIndex];
            bool ceiling = IsCeilingAction(def.Kind);

            int start = ceiling ? sector.CeilingHeight : sector.FloorHeight;
            int dest = ResolveHeight(sectorIndex, def, start);
            int ret = start;

            // A plane that would not actually travel is not worth a mover.
            if (dest == start && def.Kind != SpecialKind.DoorRaise && def.Kind != SpecialKind.Lift)
                return;

            line.Targets.Add(new ActionTarget
            {
                SectorIndex = sectorIndex,
                IsCeiling = ceiling,
                Destination = dest,
                Return = ret
            });

            MoverSector mover;
            if (!Movers.TryGetValue(sectorIndex, out mover))
            {
                mover = new MoverSector
                {
                    SectorIndex = sectorIndex,
                    MinFloor = sector.FloorHeight,
                    MaxFloor = sector.FloorHeight,
                    MinCeiling = sector.CeilingHeight,
                    MaxCeiling = sector.CeilingHeight
                };
                Movers[sectorIndex] = mover;
            }

            // Several lines may drive the same sector to different heights, so
            // the range has to cover every one of them.
            if (ceiling)
            {
                mover.MovesCeiling = true;
                mover.MinCeiling = Math.Min(mover.MinCeiling, Math.Min(dest, ret));
                mover.MaxCeiling = Math.Max(mover.MaxCeiling, Math.Max(dest, ret));
            }
            else
            {
                mover.MovesFloor = true;
                mover.MinFloor = Math.Min(mover.MinFloor, Math.Min(dest, ret));
                mover.MaxFloor = Math.Max(mover.MaxFloor, Math.Max(dest, ret));
            }
        }

        private static bool IsCeilingAction(SpecialKind kind)
        {
            switch (kind)
            {
                case SpecialKind.DoorRaise:
                case SpecialKind.DoorOpen:
                case SpecialKind.DoorClose:
                case SpecialKind.CeilingRaise:
                case SpecialKind.CeilingLower:
                    return true;
                default:
                    return false;
            }
        }

        private int ResolveHeight(int sectorIndex, SpecialDef def, int start)
        {
            var sector = _map.Sectors[sectorIndex];

            switch (def.Target)
            {
                case HeightTarget.LowestNeighbourFloor: return LowestNeighbourFloor(sectorIndex);
                case HeightTarget.HighestNeighbourFloor: return HighestNeighbourFloor(sectorIndex);
                case HeightTarget.NextHigherFloor: return NextHigherFloor(sectorIndex, start);
                case HeightTarget.EightAboveHighestFloor: return HighestNeighbourFloor(sectorIndex) + 8;
                case HeightTarget.LowestNeighbourCeiling: return LowestNeighbourCeiling(sectorIndex);
                case HeightTarget.EightBelowLowestCeiling: return LowestNeighbourCeiling(sectorIndex) - 8;
                case HeightTarget.HighestNeighbourCeiling: return HighestNeighbourCeiling(sectorIndex);
                case HeightTarget.OwnFloor: return sector.FloorHeight;
                case HeightTarget.EightAboveOwnFloor: return sector.FloorHeight + 8;
                case HeightTarget.DoorOpenHeight: return LowestNeighbourCeiling(sectorIndex) - 4;
                case HeightTarget.FloorPlus24: return sector.FloorHeight + 24;
                case HeightTarget.FloorPlus32: return sector.FloorHeight + 32;
                default: return start;
            }
        }

        // --------------------------------------------------- surrounding queries

        private void BuildNeighbours()
        {
            _neighbours = new List<int>[_map.Sectors.Length];
            for (int i = 0; i < _neighbours.Length; i++) _neighbours[i] = new List<int>();

            for (int i = 0; i < _map.Linedefs.Length; i++)
            {
                var ld = _map.Linedefs[i];
                if (!ld.IsTwoSided) continue;

                int a = _map.Sidedefs[ld.RightSidedef].Sector;
                int b = _map.Sidedefs[ld.LeftSidedef].Sector;
                if (a == b) continue;
                if (a >= _neighbours.Length || b >= _neighbours.Length) continue;

                if (!_neighbours[a].Contains(b)) _neighbours[a].Add(b);
                if (!_neighbours[b].Contains(a)) _neighbours[b].Add(a);
            }
        }

        private int LowestNeighbourFloor(int s)
        {
            int h = _map.Sectors[s].FloorHeight;
            foreach (int n in _neighbours[s])
                if (_map.Sectors[n].FloorHeight < h) h = _map.Sectors[n].FloorHeight;
            return h;
        }

        private int HighestNeighbourFloor(int s)
        {
            // Doom starts this search well below any real floor rather than at
            // the sector's own height.
            int h = -500;
            foreach (int n in _neighbours[s])
                if (_map.Sectors[n].FloorHeight > h) h = _map.Sectors[n].FloorHeight;
            return _neighbours[s].Count > 0 ? h : _map.Sectors[s].FloorHeight;
        }

        private int NextHigherFloor(int s, int current)
        {
            int best = int.MaxValue;
            foreach (int n in _neighbours[s])
            {
                int f = _map.Sectors[n].FloorHeight;
                if (f > current && f < best) best = f;
            }
            return best == int.MaxValue ? current : best;
        }

        private int LowestNeighbourCeiling(int s)
        {
            int h = int.MaxValue;
            foreach (int n in _neighbours[s])
                if (_map.Sectors[n].CeilingHeight < h) h = _map.Sectors[n].CeilingHeight;
            return h == int.MaxValue ? _map.Sectors[s].CeilingHeight : h;
        }

        private int HighestNeighbourCeiling(int s)
        {
            int h = 0;
            foreach (int n in _neighbours[s])
                if (_map.Sectors[n].CeilingHeight > h) h = _map.Sectors[n].CeilingHeight;
            return _neighbours[s].Count > 0 ? h : _map.Sectors[s].CeilingHeight;
        }

        // ------------------------------------------------------------ Lua output

        /// <summary>
        /// Emits the data as a Lua chunk. Heights stay in map units and the
        /// runtime scales them, which keeps the numbers readable and matches the
        /// units the movement speeds are expressed in.
        /// </summary>
        public string EmitLua()
        {
            var inv = CultureInfo.InvariantCulture;
            var sb = new StringBuilder();

            sb.AppendLine("-- Generated by LevelActions. Do not edit.");
            sb.AppendLine("local LEVEL = {}");
            sb.AppendLine("LEVEL.movers = {");
            foreach (var m in Movers.Values)
            {
                if (m.MovesFloor)
                    sb.AppendLine(string.Format(inv,
                        "  {{ obj=\"{0}\", start={1}, min={2}, max={3}, x1={4}, y1={5}, x2={6}, y2={7} }},",
                        m.FloorObject, m.StartFloor, m.MinFloor, m.MaxFloor,
                        m.MinX, m.MinY, m.MaxX, m.MaxY));
                if (m.MovesCeiling)
                    sb.AppendLine(string.Format(inv,
                        "  {{ obj=\"{0}\", start={1}, min={2}, max={3}, x1={4}, y1={5}, x2={6}, y2={7} }},",
                        m.CeilingObject, m.StartCeiling, m.MinCeiling, m.MaxCeiling,
                        m.MinX, m.MinY, m.MaxX, m.MaxY));
            }
            sb.AppendLine("}");

            sb.AppendLine("LEVEL.lines = {");
            foreach (var l in Lines)
            {
                sb.Append(string.Format(inv,
                    "  {{ line={0}, x1={1}, y1={2}, x2={3}, y2={4}, kind=\"{5}\", trig=\"{6}\", rep={7}, key={8}, speed={9}, wait={10}, t={{",
                    l.LineIndex,
                    l.A.x, l.A.y, l.B.x, l.B.y,
                    KindName(l.Def.Kind), TriggerName(l.Def.Trigger),
                    l.Def.Repeatable ? "true" : "false",
                    (int)l.Def.Key,
                    l.Def.Speed.ToString("0.###", inv),
                    l.Def.Wait));

                foreach (var t in l.Targets)
                {
                    sb.Append(string.Format(inv,
                        "{{obj=\"{0}{1}\",dest={2},ret={3}}},",
                        t.IsCeiling ? "C" : "F", t.SectorIndex, t.Destination, t.Return));
                }
                sb.AppendLine("} },");
            }
            sb.AppendLine("}");

            // Switch walls: the runtime swaps the object's material to
            // its "pressed" partner when the line fires, and reverts
            // it after about a second. "sub" is the 0-based index of
            // the empty submesh that carries the on-material.
            sb.AppendLine("LEVEL.switches = {");
            foreach (var s in Switches)
            {
                sb.AppendLine(string.Format(inv,
                    "  {{ line={0}, obj=\"SW{0}\", sub=1, off=\"{1}\", on=\"{2}\" }},",
                    s.LineIndex, s.OffTexture, s.OnTexture));
            }
            sb.AppendLine("}");
            // Anything the baker wants to append (things, damage sectors) has
            // already been written into LEVEL by ExtraLua.
            if (!string.IsNullOrEmpty(ExtraLua)) sb.Append(ExtraLua);
            // Loaded with load() and called, so the chunk has to hand the table back.
            sb.AppendLine("return LEVEL");

            return sb.ToString();
        }

        private static string KindName(SpecialKind k)
        {
            switch (k)
            {
                case SpecialKind.DoorRaise: return "doorRaise";
                case SpecialKind.DoorOpen: return "doorOpen";
                case SpecialKind.DoorClose: return "doorClose";
                case SpecialKind.FloorRaise: return "floorRaise";
                case SpecialKind.FloorLower: return "floorLower";
                case SpecialKind.CeilingRaise: return "ceilRaise";
                case SpecialKind.CeilingLower: return "ceilLower";
                case SpecialKind.Lift: return "lift";
                case SpecialKind.Exit: return "exit";
                default: return "none";
            }
        }

        private static string TriggerName(TriggerKind t)
        {
            switch (t)
            {
                case TriggerKind.Use: return "use";
                case TriggerKind.Walk: return "walk";
                case TriggerKind.Gun: return "gun";
                default: return "none";
            }
        }

        public string Describe()
        {
            var byKind = new Dictionary<SpecialKind, int>();
            var byTrigger = new Dictionary<TriggerKind, int>();
            foreach (var l in Lines)
            {
                int n;
                byKind.TryGetValue(l.Def.Kind, out n); byKind[l.Def.Kind] = n + 1;
                byTrigger.TryGetValue(l.Def.Trigger, out n); byTrigger[l.Def.Trigger] = n + 1;
            }

            int movingFloors = 0, movingCeilings = 0;
            foreach (var m in Movers.Values)
            {
                if (m.MovesFloor) movingFloors++;
                if (m.MovesCeiling) movingCeilings++;
            }

            var sb = new StringBuilder();
            sb.AppendLine("ACTIONS");
            sb.AppendLine("  action lines      : " + Lines.Count);
            foreach (var kv in byKind) sb.AppendLine("    " + KindName(kv.Key).PadRight(11) + kv.Value);
            sb.AppendLine("  by trigger        :");
            foreach (var kv in byTrigger) sb.AppendLine("    " + TriggerName(kv.Key).PadRight(11) + kv.Value);
            sb.AppendLine("  mover sectors     : " + Movers.Count +
                          "  (floors " + movingFloors + ", ceilings " + movingCeilings + ")");
            sb.AppendLine("  skipped unknown   : " + SkippedUnknownSpecial +
                          " lines, " + UnknownSpecials.Count + " distinct specials");
            sb.AppendLine("  skipped no target : " + SkippedNoTarget);
            return sb.ToString();
        }
    }

    /// <summary>
    /// The line special table. Numbers follow the original game: the letter pair
    /// in the usual documentation means trigger and repeatability, so D and S are
    /// used by hand, W is walked over, G is shot, 1 fires once and R repeats.
    /// Lights, teleports, stairs, crushers and donuts are deliberately absent —
    /// they need machinery this port does not have yet, and a line left out is
    /// simply inert rather than wrong.
    /// </summary>
    public static class LineSpecials
    {
        // Doom's own speeds, in map units per tic.
        private const float DoorSpeed = 2f;
        private const float DoorSpeedFast = 4f;
        private const float FloorSpeed = 1f;
        private const float LiftSpeed = 4f;
        private const float LiftSpeedFast = 8f;

        // Tics to hold open before returning.
        private const int DoorWait = 150;
        private const int LiftWait = 105;

        private static readonly Dictionary<int, SpecialDef> Table = new Dictionary<int, SpecialDef>();

        static LineSpecials()
        {
            // ---- manual doors: acted on by using the line itself ----
            Door(1, TriggerKind.Use, true, true, SpecialKind.DoorRaise, DoorSpeed, KeyKind.None);
            Door(26, TriggerKind.Use, true, true, SpecialKind.DoorRaise, DoorSpeed, KeyKind.Blue);
            Door(27, TriggerKind.Use, true, true, SpecialKind.DoorRaise, DoorSpeed, KeyKind.Yellow);
            Door(28, TriggerKind.Use, true, true, SpecialKind.DoorRaise, DoorSpeed, KeyKind.Red);
            Door(31, TriggerKind.Use, false, true, SpecialKind.DoorOpen, DoorSpeed, KeyKind.None);
            Door(32, TriggerKind.Use, false, true, SpecialKind.DoorOpen, DoorSpeed, KeyKind.Blue);
            Door(33, TriggerKind.Use, false, true, SpecialKind.DoorOpen, DoorSpeed, KeyKind.Red);
            Door(34, TriggerKind.Use, false, true, SpecialKind.DoorOpen, DoorSpeed, KeyKind.Yellow);
            Door(117, TriggerKind.Use, true, true, SpecialKind.DoorRaise, DoorSpeedFast, KeyKind.None);
            Door(118, TriggerKind.Use, false, true, SpecialKind.DoorOpen, DoorSpeedFast, KeyKind.None);

            // ---- tagged doors ----
            Door(4, TriggerKind.Walk, false, false, SpecialKind.DoorRaise, DoorSpeed, KeyKind.None);
            Door(29, TriggerKind.Use, false, false, SpecialKind.DoorRaise, DoorSpeed, KeyKind.None);
            Door(63, TriggerKind.Use, true, false, SpecialKind.DoorRaise, DoorSpeed, KeyKind.None);
            Door(90, TriggerKind.Walk, true, false, SpecialKind.DoorRaise, DoorSpeed, KeyKind.None);
            Door(105, TriggerKind.Walk, true, false, SpecialKind.DoorRaise, DoorSpeedFast, KeyKind.None);
            Door(108, TriggerKind.Walk, false, false, SpecialKind.DoorRaise, DoorSpeedFast, KeyKind.None);
            Door(111, TriggerKind.Use, false, false, SpecialKind.DoorRaise, DoorSpeedFast, KeyKind.None);
            Door(114, TriggerKind.Use, true, false, SpecialKind.DoorRaise, DoorSpeedFast, KeyKind.None);

            Door(2, TriggerKind.Walk, false, false, SpecialKind.DoorOpen, DoorSpeed, KeyKind.None);
            Door(46, TriggerKind.Gun, true, false, SpecialKind.DoorOpen, DoorSpeed, KeyKind.None);
            Door(61, TriggerKind.Use, true, false, SpecialKind.DoorOpen, DoorSpeed, KeyKind.None);
            Door(86, TriggerKind.Walk, true, false, SpecialKind.DoorOpen, DoorSpeed, KeyKind.None);
            Door(103, TriggerKind.Use, false, false, SpecialKind.DoorOpen, DoorSpeed, KeyKind.None);
            Door(106, TriggerKind.Walk, true, false, SpecialKind.DoorOpen, DoorSpeedFast, KeyKind.None);
            Door(109, TriggerKind.Walk, false, false, SpecialKind.DoorOpen, DoorSpeedFast, KeyKind.None);
            Door(112, TriggerKind.Use, false, false, SpecialKind.DoorOpen, DoorSpeedFast, KeyKind.None);
            Door(115, TriggerKind.Use, true, false, SpecialKind.DoorOpen, DoorSpeedFast, KeyKind.None);
            Door(133, TriggerKind.Use, false, false, SpecialKind.DoorOpen, DoorSpeedFast, KeyKind.Blue);
            Door(135, TriggerKind.Use, false, false, SpecialKind.DoorOpen, DoorSpeedFast, KeyKind.Red);
            Door(137, TriggerKind.Use, false, false, SpecialKind.DoorOpen, DoorSpeedFast, KeyKind.Yellow);
            Door(99, TriggerKind.Use, true, false, SpecialKind.DoorOpen, DoorSpeedFast, KeyKind.Blue);
            Door(134, TriggerKind.Use, true, false, SpecialKind.DoorOpen, DoorSpeedFast, KeyKind.Red);
            Door(136, TriggerKind.Use, true, false, SpecialKind.DoorOpen, DoorSpeedFast, KeyKind.Yellow);

            // Closing doors travel down to their own floor.
            Close(3, TriggerKind.Walk, false, DoorSpeed);
            Close(42, TriggerKind.Use, true, DoorSpeed);
            Close(50, TriggerKind.Use, false, DoorSpeed);
            Close(75, TriggerKind.Walk, true, DoorSpeed);
            Close(107, TriggerKind.Walk, true, DoorSpeedFast);
            Close(110, TriggerKind.Walk, false, DoorSpeedFast);
            Close(113, TriggerKind.Use, false, DoorSpeedFast);
            Close(116, TriggerKind.Use, true, DoorSpeedFast);

            // ---- lifts ----
            Lift(10, TriggerKind.Walk, false, LiftSpeed);
            Lift(21, TriggerKind.Use, false, LiftSpeed);
            Lift(62, TriggerKind.Use, true, LiftSpeed);
            Lift(88, TriggerKind.Walk, true, LiftSpeed);
            Lift(120, TriggerKind.Walk, true, LiftSpeedFast);
            Lift(121, TriggerKind.Walk, false, LiftSpeedFast);
            Lift(122, TriggerKind.Use, false, LiftSpeedFast);
            Lift(123, TriggerKind.Use, true, LiftSpeedFast);

            // ---- floors up ----
            Floor(5, TriggerKind.Walk, false, SpecialKind.FloorRaise, HeightTarget.LowestNeighbourCeiling);
            Floor(24, TriggerKind.Gun, false, SpecialKind.FloorRaise, HeightTarget.LowestNeighbourCeiling);
            Floor(64, TriggerKind.Use, true, SpecialKind.FloorRaise, HeightTarget.LowestNeighbourCeiling);
            Floor(91, TriggerKind.Walk, true, SpecialKind.FloorRaise, HeightTarget.LowestNeighbourCeiling);
            Floor(101, TriggerKind.Use, false, SpecialKind.FloorRaise, HeightTarget.LowestNeighbourCeiling);

            Floor(18, TriggerKind.Use, false, SpecialKind.FloorRaise, HeightTarget.NextHigherFloor);
            Floor(69, TriggerKind.Use, true, SpecialKind.FloorRaise, HeightTarget.NextHigherFloor);
            Floor(119, TriggerKind.Walk, false, SpecialKind.FloorRaise, HeightTarget.NextHigherFloor);
            Floor(128, TriggerKind.Walk, true, SpecialKind.FloorRaise, HeightTarget.NextHigherFloor);
            Floor(20, TriggerKind.Use, false, SpecialKind.FloorRaise, HeightTarget.NextHigherFloor);
            Floor(22, TriggerKind.Walk, false, SpecialKind.FloorRaise, HeightTarget.NextHigherFloor);
            Floor(68, TriggerKind.Use, true, SpecialKind.FloorRaise, HeightTarget.NextHigherFloor);
            Floor(95, TriggerKind.Walk, true, SpecialKind.FloorRaise, HeightTarget.NextHigherFloor);
            Floor(129, TriggerKind.Walk, true, SpecialKind.FloorRaise, HeightTarget.NextHigherFloor, FloorSpeed * 4f);
            Floor(130, TriggerKind.Walk, false, SpecialKind.FloorRaise, HeightTarget.NextHigherFloor, FloorSpeed * 4f);
            Floor(131, TriggerKind.Use, false, SpecialKind.FloorRaise, HeightTarget.NextHigherFloor, FloorSpeed * 4f);
            Floor(132, TriggerKind.Use, true, SpecialKind.FloorRaise, HeightTarget.NextHigherFloor, FloorSpeed * 4f);

            Floor(55, TriggerKind.Use, false, SpecialKind.FloorRaise, HeightTarget.EightBelowLowestCeiling);
            Floor(56, TriggerKind.Walk, false, SpecialKind.FloorRaise, HeightTarget.EightBelowLowestCeiling);
            Floor(65, TriggerKind.Use, true, SpecialKind.FloorRaise, HeightTarget.EightBelowLowestCeiling);
            Floor(94, TriggerKind.Walk, true, SpecialKind.FloorRaise, HeightTarget.EightBelowLowestCeiling);

            Floor(58, TriggerKind.Walk, false, SpecialKind.FloorRaise, HeightTarget.FloorPlus24);
            Floor(92, TriggerKind.Walk, true, SpecialKind.FloorRaise, HeightTarget.FloorPlus24);
            Floor(15, TriggerKind.Use, false, SpecialKind.FloorRaise, HeightTarget.FloorPlus24);
            Floor(66, TriggerKind.Use, true, SpecialKind.FloorRaise, HeightTarget.FloorPlus24);
            Floor(59, TriggerKind.Walk, false, SpecialKind.FloorRaise, HeightTarget.FloorPlus24);
            Floor(93, TriggerKind.Walk, true, SpecialKind.FloorRaise, HeightTarget.FloorPlus24);
            Floor(14, TriggerKind.Use, false, SpecialKind.FloorRaise, HeightTarget.FloorPlus32);
            Floor(67, TriggerKind.Use, true, SpecialKind.FloorRaise, HeightTarget.FloorPlus32);

            // ---- floors down ----
            Floor(19, TriggerKind.Walk, false, SpecialKind.FloorLower, HeightTarget.HighestNeighbourFloor);
            Floor(45, TriggerKind.Use, true, SpecialKind.FloorLower, HeightTarget.HighestNeighbourFloor);
            Floor(83, TriggerKind.Walk, true, SpecialKind.FloorLower, HeightTarget.HighestNeighbourFloor);
            Floor(102, TriggerKind.Use, false, SpecialKind.FloorLower, HeightTarget.HighestNeighbourFloor);

            Floor(23, TriggerKind.Use, false, SpecialKind.FloorLower, HeightTarget.LowestNeighbourFloor);
            Floor(38, TriggerKind.Walk, false, SpecialKind.FloorLower, HeightTarget.LowestNeighbourFloor);
            Floor(60, TriggerKind.Use, true, SpecialKind.FloorLower, HeightTarget.LowestNeighbourFloor);
            Floor(82, TriggerKind.Walk, true, SpecialKind.FloorLower, HeightTarget.LowestNeighbourFloor);
            Floor(37, TriggerKind.Walk, false, SpecialKind.FloorLower, HeightTarget.LowestNeighbourFloor);
            Floor(84, TriggerKind.Walk, true, SpecialKind.FloorLower, HeightTarget.LowestNeighbourFloor);

            Floor(36, TriggerKind.Walk, false, SpecialKind.FloorLower, HeightTarget.EightAboveHighestFloor, FloorSpeed * 4f);
            Floor(70, TriggerKind.Use, true, SpecialKind.FloorLower, HeightTarget.EightAboveHighestFloor, FloorSpeed * 4f);
            Floor(71, TriggerKind.Use, false, SpecialKind.FloorLower, HeightTarget.EightAboveHighestFloor, FloorSpeed * 4f);
            Floor(98, TriggerKind.Walk, true, SpecialKind.FloorLower, HeightTarget.EightAboveHighestFloor, FloorSpeed * 4f);

            // ---- ceilings ----
            Ceiling(40, TriggerKind.Walk, false, SpecialKind.CeilingRaise, HeightTarget.HighestNeighbourCeiling);
            Ceiling(41, TriggerKind.Use, false, SpecialKind.CeilingLower, HeightTarget.OwnFloor);
            Ceiling(43, TriggerKind.Use, true, SpecialKind.CeilingLower, HeightTarget.OwnFloor);
            Ceiling(44, TriggerKind.Walk, false, SpecialKind.CeilingLower, HeightTarget.EightAboveOwnFloor);
            Ceiling(49, TriggerKind.Use, false, SpecialKind.CeilingLower, HeightTarget.EightAboveOwnFloor);
            Ceiling(72, TriggerKind.Walk, true, SpecialKind.CeilingLower, HeightTarget.EightAboveOwnFloor);

            // ---- level exit ----
            Exit(11, TriggerKind.Use);
            Exit(51, TriggerKind.Use);
            Exit(52, TriggerKind.Walk);
            Exit(124, TriggerKind.Walk);
        }

        private static void Door(int id, TriggerKind trig, bool rep, bool manual,
                                 SpecialKind kind, float speed, KeyKind key)
        {
            Table[id] = new SpecialDef
            {
                Kind = kind,
                Trigger = trig,
                Repeatable = rep,
                Manual = manual,
                Target = HeightTarget.DoorOpenHeight,
                Speed = speed,
                Wait = kind == SpecialKind.DoorRaise ? DoorWait : 0,
                Key = key
            };
        }

        private static void Close(int id, TriggerKind trig, bool rep, float speed)
        {
            Table[id] = new SpecialDef
            {
                Kind = SpecialKind.DoorClose,
                Trigger = trig,
                Repeatable = rep,
                Manual = false,
                Target = HeightTarget.OwnFloor,
                Speed = speed,
                Wait = 0,
                Key = KeyKind.None
            };
        }

        private static void Lift(int id, TriggerKind trig, bool rep, float speed)
        {
            Table[id] = new SpecialDef
            {
                Kind = SpecialKind.Lift,
                Trigger = trig,
                Repeatable = rep,
                Manual = false,
                Target = HeightTarget.LowestNeighbourFloor,
                Speed = speed,
                Wait = LiftWait,
                Key = KeyKind.None
            };
        }

        private static void Floor(int id, TriggerKind trig, bool rep,
                                  SpecialKind kind, HeightTarget target, float speed = FloorSpeed)
        {
            Table[id] = new SpecialDef
            {
                Kind = kind,
                Trigger = trig,
                Repeatable = rep,
                Manual = false,
                Target = target,
                Speed = speed,
                Wait = 0,
                Key = KeyKind.None
            };
        }

        private static void Ceiling(int id, TriggerKind trig, bool rep,
                                    SpecialKind kind, HeightTarget target)
        {
            Table[id] = new SpecialDef
            {
                Kind = kind,
                Trigger = trig,
                Repeatable = rep,
                Manual = false,
                Target = target,
                Speed = FloorSpeed,
                Wait = 0,
                Key = KeyKind.None
            };
        }

        private static void Exit(int id, TriggerKind trig)
        {
            Table[id] = new SpecialDef
            {
                Kind = SpecialKind.Exit,
                Trigger = trig,
                Repeatable = false,
                Manual = false,
                Target = HeightTarget.None,
                Speed = 0f,
                Wait = 0,
                Key = KeyKind.None
            };
        }

        public static SpecialDef Lookup(int special)
        {
            SpecialDef def;
            return Table.TryGetValue(special, out def) ? def : default(SpecialDef);
        }

        public static int KnownCount { get { return Table.Count; } }
    }
}
