// ScaledMap - a "<map> (custom size)" entry in the map list, or that entry at one chosen size. Wraps a stock map and
// stretches it after vanilla has loaded it, before the game reads anything from it (pathfinding, map border, camera
// limits, spawns, objectives, radar tree).
//
// The size is part of the key ("<stock key>_MapScale@80" = 80 km across). The host's launch options carry that key, vanilla
// sends it to everyone in LoadMapByKey, and MapPatches turns it back into the right size on every machine. So server and
// clients always use the same number, also in save files.
// Everything is changed on the loaded instance, never on the stock prefab or the stock list entry.

using System;
using System.Globalization;
using Cameras;
using Game;
using Game.Map;
using Mirror;
using Networking;
using RSG;
using UnityEngine;
using Utility;
using Object = UnityEngine.Object;

namespace MapScale
{
    public class ScaledMap : ISkirmishBattlespaceInfo
    {
        // 1 game unit = 10 m, so 1 km across = 50 units of radius.
        public const float RadiusPerKm = 50f;
        public const int MaxKm = 100;
        public const string KeySuffix = "_MapScale";
        private const char SizeMark = '@';

        private readonly ISkirmishBattlespaceInfo _source;
        private readonly string _baseKey;
        private readonly string _key;
        private readonly int _km; // 0 = no size chosen: the list entry, loads at stock size
        private ulong? _modId;

        private Battlespace _instance;
        private OctreeData _octree;

        // The stock map's own size in km across; where the slider starts.
        public int StockKm { get; }
        public int StartKm => _km > 0 ? _km : StockKm;
        public string BaseKey => _baseKey;

        public ScaledMap(ISkirmishBattlespaceInfo source, int stockKm, ulong modId)
            : this(source, stockKm, modId, 0) { }

        private ScaledMap(ISkirmishBattlespaceInfo source, int stockKm, ulong? modId, int km)
        {
            _source = source;
            StockKm = stockKm;
            _modId = modId;
            _km = km;
            _baseKey = source.MapKey + KeySuffix;
            _key = km > 0 ? _baseKey + SizeMark + km.ToString(CultureInfo.InvariantCulture) : _baseKey;
        }

        public ScaledMap AtSize(int km)
        {
            return new ScaledMap(_source, StockKm, _modId, Mathf.Clamp(km, StockKm, MaxKm));
        }

        // Splits "<base key>@80" into its parts. False for every other key, stock ones included.
        public static bool TrySplitKey(string key, out string baseKey, out int km)
        {
            baseKey = null;
            km = 0;
            if (string.IsNullOrEmpty(key))
                return false;
            int mark = key.LastIndexOf(SizeMark);
            if (mark < 0 || !key.Substring(0, mark).EndsWith(KeySuffix, StringComparison.Ordinal))
                return false;
            if (!int.TryParse(key.Substring(mark + 1), NumberStyles.None, CultureInfo.InvariantCulture, out km) || km <= 0)
                return false;
            baseKey = key.Substring(0, mark);
            return true;
        }

        // Vanilla map names are plain text too: chat votes and server map rotations match on MapName.
        public string MapName => _km > 0 ? $"{_source.MapName} {_km}km" : _source.MapName + " (custom size)";
        public string DisplayName => $"{MapName} ({_source.MaxPlayers}P)";
        public string MapKey => _key;
        public string MapAddress => _key;
        public ulong? SourceModId { get => _modId; set => _modId = value; }

        // Everything else comes from the stock map. Once loaded, it answers from the instance we stretched.
        public Texture2D MapImage => _source.MapImage;
        public int MaxPlayers => _source.MaxPlayers;
        public bool HasCentralObjective => _source.HasCentralObjective;
        public Vector3? CentralObjectivePosition => _source.CentralObjectivePosition;
        public int DistributedObjectiveCount => _source.DistributedObjectiveCount;
        public Vector3[] DistributedObjectives => _source.DistributedObjectives;
        public bool HasTeamAHome => _source.HasTeamAHome;
        public Vector3? TeamAHomePosition => _source.TeamAHomePosition;
        public bool HasTeamBHome => _source.HasTeamBHome;
        public Vector3? TeamBHomePosition => _source.TeamBHomePosition;
        public PreferredScenarioSettings? GetSettingsForScenario(string scenarioKey) => _source.GetSettingsForScenario(scenarioKey);
        public int GetTeamSpawnCount(TeamIdentifier team) => _source.GetTeamSpawnCount(team);

        public float Progress => _source.Progress;
        public bool Done => _source.Done;

        public IPromise<Battlespace> InstantiateMap(Transform levelGeoRoot, MapLoadingData additionalMapData)
        {
            Promise<Battlespace> output = new Promise<Battlespace>();
            _source.InstantiateMap(levelGeoRoot, additionalMapData).Done(map =>
            {
                try
                {
                    Stretch(map);
                }
                catch (Exception e)
                {
                    // A half stretched map would differ from the other players' map. Vanilla leaves the match on a reject.
                    output.Reject(e);
                    return;
                }
                output.Resolve(map);
            }, output.Reject);
            return output;
        }

        public void ReleaseMap()
        {
            _source.ReleaseMap();
            _instance = null;
            if (_octree != null)
            {
                Object.Destroy(_octree.Tree);
                Object.Destroy(_octree.Graph);
                Object.Destroy(_octree);
                _octree = null;
            }
        }

        // For save files: the instance carries our key, so its own reference leads back to this entry.
        public SavedBattlespaceLoaderReference GetReference()
        {
            return ((ISkirmishBattlespaceLoader)(_instance != null ? _instance : (object)_source)).GetReference();
        }

        private void Stretch(Battlespace map)
        {
            if (map == null)
                throw new InvalidOperationException($"{MapScaleEntry.LogTag} {MapName}: stock map did not load.");
            _instance = map;
            if (map.MapKey == _key)
                return; // vanilla handed back an instance that is already stretched

            map.MapKey = _key;
            float oldRadius = map.Radius;
            float newRadius = StartKm * RadiusPerKm;
            if (Mathf.Approximately(newRadius, oldRadius))
                return; // stock size

            float factor = newRadius / oldRadius;

            // Pathfinding data is whole numbers, so it picks the nearest factor that keeps them whole (within 3% on the
            // stock maps). Rocks, spawns and objectives use that same factor, so routes always fit the rocks exactly.
            // Only the map border below is set to exactly the chosen size.
            OctreeData stock = map.PathfindingOctree;
            if (stock != null && stock.Tree != null && stock.Graph != null)
            {
                NavScaler.Result nav = NavScaler.Scale(stock.Tree.text, stock.Graph.text, factor);
                factor = nav.Factor;
                _octree = ScriptableObject.CreateInstance<OctreeData>();
                _octree.SetAssetReferences(new TextAsset(nav.Tree), new TextAsset(nav.Graph));
                MapFields.Pathfinding.SetValue(map, _octree);
            }

            map.transform.localScale *= factor;
            map.transform.localPosition *= factor;

            MapFields.Radius.SetValue(map, newRadius);
            MapFields.SpawnRadius.SetValue(map, map.SpawnRadius * factor);
            if (map.BacklineRadius > 0f) // -1 = not set
                MapFields.BacklineRadius.SetValue(map, map.BacklineRadius * factor);
            MapFields.BacklineCoverRadius.SetValue(map, map.BacklineCoverRadius * factor);

            // These are plain numbers, not objects under the map, so the scale above doesn't move them.
            Vector3[] objectives = map.DistributedObjectives;
            if (objectives != null)
                for (int i = 0; i < objectives.Length; i++)
                    objectives[i] *= factor;

            GrowVisibilityMatrix(newRadius);
            if (NetworkClient.active)
                ExtendCameraRange(newRadius);

            // Time is stopped while loading, so physics would keep the old rock positions until the first tick.
            Physics.SyncTransforms();

            Debug.Log($"{MapScaleEntry.LogTag} {MapName}: radius {oldRadius} -> {map.Radius}, rocks and spawns x{factor:0.####}.");
        }

        // Vanilla's grid for seeing ships by eye ends at 17.5 km from the centre. Outside it, ships neither see nor are seen.
        // The grid belongs to the match scene, so it is back to normal in the next match.
        private static void GrowVisibilityMatrix(float radius)
        {
            VisibilityMatrix matrix = MapFields.MatrixInstance.GetValue(null) as VisibilityMatrix;
            if (matrix == null)
            {
                Debug.LogWarning($"{MapScaleEntry.LogTag} No visibility grid in this scene, left alone.");
                return;
            }

            int oldHalf = (int)MapFields.MatrixHalfCount.GetValue(matrix);
            int newHalf = Mathf.CeilToInt(radius / VisCellCoordinate.CellSize) + 2;
            if (newHalf <= oldHalf)
                return;

            var oldCells = (VisibilityCell[,,])MapFields.MatrixCells.GetValue(matrix);
            var newCells = new VisibilityCell[newHalf * 2, newHalf * 2, newHalf * 2];
            int shift = newHalf - oldHalf;
            if (oldCells != null)
                for (int x = 0; x < oldCells.GetLength(0); x++)
                    for (int y = 0; y < oldCells.GetLength(1); y++)
                        for (int z = 0; z < oldCells.GetLength(2); z++)
                            newCells[x + shift, y + shift, z + shift] = oldCells[x, y, z];

            MapFields.MatrixCells.SetValue(matrix, newCells);
            MapFields.MatrixHalfCount.SetValue(matrix, newHalf);
        }

        // Vanilla lets the camera sit 3 radii away from a point up to 1.5 radii off centre, and draws up to 15000 units.
        // From about 55 km on, the far edge of the map would be cut off. Scene camera, so normal again in the next match.
        private static void ExtendCameraRange(float radius)
        {
            SkirmishGameManager game = SkirmishGameManager.Instance;
            ImprovedOrbitCamera rig = game != null ? game.CameraRig : null;
            Camera cam = rig != null ? MapFields.RigCamera.GetValue(rig) as Camera : null;
            if (cam != null)
                cam.farClipPlane = Mathf.Max(cam.farClipPlane, radius * 5.5f);
        }
    }
}
