using ExileCore;
using ExileCore.Shared.Helpers;
using ExileCore.Shared.Interfaces;
using GameOffsets;
using GameOffsets.Native;
using System.Collections.Concurrent;
using System.Numerics;

namespace AutoExile.Systems
{
    /// <summary>
    /// Reads tile metadata from terrain data to locate named landmarks (boss rooms,
    /// league mechanics, exits, etc.) even beyond render range.
    /// Tile positions are stored in grid coordinates (same space as GridPosNum).
    /// </summary>
    public class TileMap
    {
        private ConcurrentDictionary<string, List<Vector2>> _tiles = new();
        private bool _loaded;
        private string _loadedArea = "";
        public int TileCount => _tiles.Count;
        public bool IsLoaded => _loaded;
        public string LoadedArea => _loadedArea;

        /// <summary>
        /// Read tile data from terrain. Call once per zone (on area change).
        /// </summary>
        public bool Load(GameController gc)
        {
            try
            {
                var data = gc?.IngameState?.Data;
                if (data == null)
                    return false;

                var tilesList = data.Tiles;
                if (tilesList == null || tilesList.Count == 0)
                    return false;

                var terrain = data.Terrain;
                int maxCoordX = 0, maxCoordY = 0;
                for (int i = 0; i < tilesList.Count; i++)
                {
                    var tile = tilesList[i];
                    if (tile == null) continue;
                    if (tile.Coordinate.X > maxCoordX) maxCoordX = tile.Coordinate.X;
                    if (tile.Coordinate.Y > maxCoordY) maxCoordY = tile.Coordinate.Y;
                }

                // Scale tile indices to grid coordinates (23x23 per tile) if Coordinate is in tile units
                bool isTileUnits = terrain.NumCols > 0 && terrain.NumRows > 0 &&
                                   maxCoordX <= terrain.NumCols && maxCoordY <= terrain.NumRows;
                float scale = isTileUnits ? 23f : 1f;

                var tiles = new ConcurrentDictionary<string, List<Vector2>>();
                for (int i = 0; i < tilesList.Count; i++)
                {
                    var tile = tilesList[i];
                    if (tile == null) continue;

                    var gridPos = new Vector2(
                        tile.Coordinate.X * scale,
                        tile.Coordinate.Y * scale
                    );

                    if (!string.IsNullOrEmpty(tile.Path))
                        tiles.GetOrAdd(tile.Path, _ => new List<Vector2>()).Add(gridPos);

                    if (!string.IsNullOrEmpty(tile.Name))
                        tiles.GetOrAdd(tile.Name, _ => new List<Vector2>()).Add(gridPos);
                }

                _tiles = tiles;
                _loaded = true;
                _loadedArea = gc?.Area?.CurrentArea?.Name ?? "unknown";
                return true;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Clear tile data (call on area change before reloading).
        /// </summary>
        public void Clear()
        {
            _tiles.Clear();
            _loaded = false;
            _loadedArea = "";
        }

        /// <summary>
        /// Find tile position by name. Tries exact match first, then substring.
        /// Returns position in GRID coordinates (multiply by GridToWorld for world coords).
        /// </summary>
        public Vector2? FindTilePosition(string searchString, Vector2 playerGridPos)
        {
            if (string.IsNullOrEmpty(searchString) || !_loaded)
                return null;

            // Exact match first
            if (_tiles.TryGetValue(searchString, out var exactResults) && exactResults.Count > 0)
            {
                return exactResults
                    .OrderBy(p => Vector2.Distance(playerGridPos, p))
                    .First();
            }

            // Substring search (case-insensitive)
            var searchLower = searchString.ToLowerInvariant();
            Vector2? bestMatch = null;
            float bestDist = float.MaxValue;

            foreach (var kvp in _tiles)
            {
                if (!kvp.Key.ToLowerInvariant().Contains(searchLower))
                    continue;

                foreach (var pos in kvp.Value)
                {
                    var dist = Vector2.Distance(playerGridPos, pos);
                    if (dist < bestDist)
                    {
                        bestDist = dist;
                        bestMatch = pos;
                    }
                }
            }

            return bestMatch;
        }

        /// <summary>
        /// Find all tile entries matching a search string. Returns key → positions.
        /// Useful for debug listing.
        /// </summary>
        public List<(string Key, List<Vector2> Positions)> SearchTiles(string searchString)
        {
            if (string.IsNullOrEmpty(searchString) || !_loaded)
                return new();

            var searchLower = searchString.ToLowerInvariant();
            return _tiles
                .Where(kvp => kvp.Key.ToLowerInvariant().Contains(searchLower))
                .Select(kvp => (kvp.Key, kvp.Value))
                .OrderBy(x => x.Key)
                .ToList();
        }

        /// <summary>
        /// Get positions for an exact key (no substring search).
        /// </summary>
        public List<Vector2>? GetPositions(string key)
        {
            return _tiles.TryGetValue(key, out var positions) ? positions : null;
        }

        /// <summary>
        /// Get all tile keys (for debug browsing).
        /// </summary>
        public IReadOnlyCollection<string> GetAllKeys()
        {
            return _tiles.Keys.ToList().AsReadOnly();
        }

        /// <summary>
        /// Convert grid position to world position for use with our pathfinder.
        /// </summary>
        public static Vector2 GridToWorld(Vector2 gridPos)
        {
            return gridPos * Pathfinding.GridToWorld;
        }
    }
}
