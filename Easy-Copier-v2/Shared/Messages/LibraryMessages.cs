namespace EasyCopier.Shared.Messages;

/// <summary>
/// Cross-slice message requesting the Shell to open Settings to add a source folder for a library category.
/// </summary>
/// <param name="FolderCategory">Target category key ("Game", "App", "TvAndFilm", or "OsImage").</param>
public sealed record RequestAddSourceFolderMessage(string FolderCategory);

