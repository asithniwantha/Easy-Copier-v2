using System.Security;
using EasyCopier.Shared.Models;
using EasyCopier.Shared.Platform;
using Microsoft.Extensions.DependencyInjection;

namespace EasyCopier.Features.Library.Scanning;

/// <summary>
/// Service for validating source folder paths and reading local or centrally cached game metadata files.
/// </summary>
public class SourceLibraryService : ISourceLibraryService
{
    private readonly ISourceFolderValidator _sourceFolderValidator;
    private readonly string? _customMetadataRootPath;

    /// <summary>
    /// Initializes a new instance of the <see cref="SourceLibraryService"/> class.
    /// </summary>
    [ActivatorUtilitiesConstructor]
    public SourceLibraryService(ISourceFolderValidator sourceFolderValidator)
        : this(sourceFolderValidator, null)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="SourceLibraryService"/> class with an optional metadata cache root (used in tests).
    /// </summary>
    public SourceLibraryService(ISourceFolderValidator sourceFolderValidator, string? customMetadataRootPath)
    {
        _sourceFolderValidator = sourceFolderValidator ?? throw new ArgumentNullException(nameof(sourceFolderValidator));
        _customMetadataRootPath = customMetadataRootPath;
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<SourceFolder>> ValidateSourceFoldersAsync(IEnumerable<string> folderPaths)
        => _sourceFolderValidator.ValidateSourceFoldersAsync(folderPaths);

    /// <inheritdoc />
    public Task<bool> FolderExistsAsync(string folderPath)
        => _sourceFolderValidator.FolderExistsAsync(folderPath);

    /// <inheritdoc />
    public async Task<string> GetSystemRequirementsAsync(string folderPath)
    {
        return await Task.Run(() =>
        {
            if (string.IsNullOrWhiteSpace(folderPath))
            {
                return "System requirements aren't available.";
            }

            try
            {
                string legacyReqPath = Path.Combine(folderPath, GameMetadataStorage.RequirementsFileName);
                string centralReqPath = GameMetadataStorage.GetRequirementsPath(folderPath, _customMetadataRootPath);
                string? reqFilePath = GameMetadataStorage.ResolveOrMigrateFile(legacyReqPath, centralReqPath);

                if (reqFilePath is not null && File.Exists(reqFilePath))
                {
                    return File.ReadAllText(reqFilePath);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or SecurityException)
            {
                return "Error reading system requirements.";
            }

            return "System requirements aren't available.";
        }).ConfigureAwait(false);
    }
}

