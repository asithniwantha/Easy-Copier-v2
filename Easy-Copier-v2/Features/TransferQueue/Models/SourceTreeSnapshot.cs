namespace EasyCopier.Features.TransferQueue.Models;

/// <summary>
/// Represents a relative file path and byte length discovered during source tree enumeration.
/// </summary>
public readonly record struct SourceFileEntry(string RelativePath, long Length);

/// <summary>
/// Captures all relative directories and file entries of a source folder in a single traversal.
/// </summary>
public sealed record SourceTreeSnapshot(
    IReadOnlyList<string> Directories,
    IReadOnlyList<SourceFileEntry> Files,
    long TotalBytes);

