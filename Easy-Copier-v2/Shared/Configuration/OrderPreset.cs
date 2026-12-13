namespace EasyCopier.Shared.Configuration;

/// <summary>
/// Represents a saved customer bundle / order preset containing item folder paths.
/// </summary>
public sealed record OrderPreset(string Name, IReadOnlyList<string> ItemPaths);

