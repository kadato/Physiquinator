using SQLite;

namespace Physiquinator.Core.Data;

/// <summary>
/// Records a soft-deletion timestamp so multi-device sync does not resurrect
/// items deleted on another device.
/// </summary>
[Table("SyncTombstones")]
public sealed class SyncTombstoneEntity
{
    public const string TypePlan = "plan";
    public const string TypeExercise = "exercise";
    public const string TypeSession = "session";
    public const string TypeSet = "set";
    public const string TypeBodyweight = "bodyweight";

    /// <summary>Composite key: "{EntityType}:{EntityId}".</summary>
    [PrimaryKey]
    public string Key { get; set; } = string.Empty;

    [Indexed]
    public string EntityType { get; set; } = string.Empty;

    public string EntityId { get; set; } = string.Empty;

    public DateTime DeletedAtUtc { get; set; }

    public static string MakeKey(string entityType, string entityId) => $"{entityType}:{entityId}";

    public static SyncTombstoneEntity Create(string entityType, string entityId, DateTime deletedAtUtc) => new()
    {
        Key = MakeKey(entityType, entityId),
        EntityType = entityType,
        EntityId = entityId,
        DeletedAtUtc = deletedAtUtc
    };
}
