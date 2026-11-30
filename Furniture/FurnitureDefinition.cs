using UnityEngine;

namespace Phoney.Furniture;

/// <summary>
/// Metadata and placement geometry settings for a single scanned real-life store furniture item.
/// </summary>
public sealed class FurnitureDefinition
{
    public string Id { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string PrimaryKeyword { get; set; } = string.Empty;
    public string[] AliasKeywords { get; set; } = System.Array.Empty<string>();
    public int DefaultPrice { get; set; } = 10;
    public Vector3 ColliderSize { get; set; } = new Vector3(0.20f, 0.70f, 0.20f);
    public float YOffset { get; set; } = 0.35f;
    public bool AllowPlacementOnWalls { get; set; } = false;
    public bool AllowPlacementOnCounters { get; set; } = true;
    public bool OverrideWallOffset { get; set; } = false;
    public float WallOffset { get; set; } = 0f;
    public bool HasToggleLight { get; set; } = false;
    public Vector3 SpotLightLocalPosition { get; set; } = new Vector3(0f, 0.56f, 0f);
    public Vector3 PointLightLocalPosition { get; set; } = new Vector3(0f, 0.61f, 0f);
    public Vector3 BulbLocalPosition { get; set; } = new Vector3(0f, 0.585f, 0f);
    public Vector3 DiffuserLocalPosition { get; set; } = new Vector3(0f, 0.692f, 0f);
    public Vector3 InitialShipLocalOffset { get; set; } = Vector3.zero;
    public string MeshResource { get; set; } = string.Empty;
    public string TextureResource { get; set; } = string.Empty;
    public string InfoDescription { get; set; } = string.Empty;
}
