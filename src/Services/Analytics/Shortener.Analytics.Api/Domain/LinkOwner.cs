namespace Shortener.Analytics.Api.Domain;

/// <summary>
/// Maps a short code to the identity of the user who created it and tracks
/// whether the link has been deleted. Built from <c>LinkCreated</c> and
/// <c>LinkDeleted</c> events to enforce ownership checks without crossing the
/// database-per-service boundary.
/// </summary>
/// <param name="Code">The short code (primary key).</param>
/// <param name="OwnerId">
/// The identity of the user who created this link, or <see langword="null"/>
/// for unowned/pre-auth links.
/// </param>
/// <param name="IsDeleted">
/// <see langword="true"/> when the link has been deleted so its analytics are
/// no longer exposed; <see langword="false"/> while active.
/// </param>
public sealed record LinkOwner(string Code, string? OwnerId, bool IsDeleted = false);
