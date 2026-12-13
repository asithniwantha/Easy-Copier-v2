namespace EasyCopier.Shared.Models;

/// <summary>
/// Represents a monitored source folder for library content scanning.
/// </summary>
public record SourceFolder(string FolderPath, bool IsValid, DateTime LastScanned);
