namespace Addor.Core.Configuration;

/// <summary>
/// Maps a logical repository name and description to a local working directory.
/// </summary>
public sealed record RepositoryMapping
{
    public string Name { get; init; } = string.Empty;

    public string LocalPath { get; init; } = string.Empty;

    public string Description { get; init; } = string.Empty;
}
