using System;

namespace Jellyfin.Api.Models;

/// <summary>
/// Prepared video download information.
/// </summary>
public class PreparedVideoDownloadInfoDto
{
    /// <summary>
    /// Gets or sets the prepared artifact identifier.
    /// </summary>
    public string ArtifactId { get; set; } = null!;

    /// <summary>
    /// Gets or sets the preparation status.
    /// </summary>
    public string Status { get; set; } = null!;

    /// <summary>
    /// Gets or sets the prepared artifact status url.
    /// </summary>
    public string? StatusUrl { get; set; }

    /// <summary>
    /// Gets or sets the prepared artifact download url.
    /// </summary>
    public string? DownloadUrl { get; set; }

    /// <summary>
    /// Gets or sets the prepared artifact content type.
    /// </summary>
    public string? ContentType { get; set; }

    /// <summary>
    /// Gets or sets the prepared artifact size.
    /// </summary>
    public long? Length { get; set; }

    /// <summary>
    /// Gets or sets the preparation error.
    /// </summary>
    public string? Error { get; set; }

    /// <summary>
    /// Gets or sets the created date.
    /// </summary>
    public DateTime CreatedAtUtc { get; set; }

    /// <summary>
    /// Gets or sets the last access date.
    /// </summary>
    public DateTime LastAccessUtc { get; set; }

    /// <summary>
    /// Gets or sets the expiration date.
    /// </summary>
    public DateTime ExpiresAtUtc { get; set; }
}
