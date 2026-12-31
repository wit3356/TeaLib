// Private vanilla fields that have no setter. All checked once at load; if one is gone, no maps are added.

using System.Reflection;
using Cameras;
using Game.Map;
using UnityEngine;

namespace MapScale
{
    internal static class MapFields
    {
        private const BindingFlags Inst = BindingFlags.Instance | BindingFlags.NonPublic;

        public static readonly FieldInfo Radius = typeof(Battlespace).GetField("_radius", Inst);
        public static readonly FieldInfo SpawnRadius = typeof(Battlespace).GetField("_spawnRadius", Inst);
        public static readonly FieldInfo BacklineRadius = typeof(Battlespace).GetField("_backlineRadius", Inst);
        public static readonly FieldInfo BacklineCoverRadius = typeof(Battlespace).GetField("_backlineCoverRadius", Inst);
        public static readonly FieldInfo Objectives = typeof(Battlespace).GetField("_distributedObjectivePositions", Inst);
        public static readonly FieldInfo Pathfinding = typeof(Battlespace).GetField("_pathfinding", Inst);

        public static readonly FieldInfo MatrixInstance = typeof(VisibilityMatrix).GetField("_instance", BindingFlags.Static | BindingFlags.NonPublic);
        public static readonly FieldInfo MatrixHalfCount = typeof(VisibilityMatrix).GetField("_halfCellCount", Inst);
        public static readonly FieldInfo MatrixCells = typeof(VisibilityMatrix).GetField("_cells", Inst);

        public static readonly FieldInfo RigCamera = typeof(ImprovedOrbitCamera).GetField("_mainCamera", Inst);

        // Name of the first field that is missing or has another type, or null when all are fine.
        public static string FindMissing()
        {
            if (Radius?.FieldType != typeof(float)) return "Battlespace._radius";
            if (SpawnRadius?.FieldType != typeof(float)) return "Battlespace._spawnRadius";
            if (BacklineRadius?.FieldType != typeof(float)) return "Battlespace._backlineRadius";
            if (BacklineCoverRadius?.FieldType != typeof(float)) return "Battlespace._backlineCoverRadius";
            if (Objectives?.FieldType != typeof(Vector3[])) return "Battlespace._distributedObjectivePositions";
            if (Pathfinding?.FieldType != typeof(OctreeData)) return "Battlespace._pathfinding";
            if (MatrixInstance?.FieldType != typeof(VisibilityMatrix)) return "VisibilityMatrix._instance";
            if (MatrixHalfCount?.FieldType != typeof(int)) return "VisibilityMatrix._halfCellCount";
            if (MatrixCells?.FieldType != typeof(VisibilityCell[,,])) return "VisibilityMatrix._cells";
            if (RigCamera?.FieldType != typeof(Camera)) return "ImprovedOrbitCamera._mainCamera";
            return null;
        }
    }
}
