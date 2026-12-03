namespace Shortener.Analytics.Api.Application;

/// <summary>Writes link ownership data projected from link lifecycle events.</summary>
public interface ILinkOwnerStore
{
    /// <summary>
    /// Records the owner of a newly created link, reactivating any deleted
    /// tombstone for the same code and clearing stale pre-creation stats if
    /// the code was previously deleted or reassigned.
    /// </summary>
    /// <param name="code">The short code.</param>
    /// <param name="ownerId">
    /// The owner's identity, or <see langword="null"/> for an unowned/pre-auth link.
    /// </param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    Task SetOwnerAsync(string code, string? ownerId, CancellationToken cancellationToken);

    /// <summary>
    /// Marks a deleted link's ownership record as deleted (preserving the owner
    /// identity as a tombstone) and purges its accumulated daily click counts
    /// atomically so deleted stats are never exposed or inherited.
    /// </summary>
    /// <param name="code">The short code.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    Task MarkDeletedAsync(string code, CancellationToken cancellationToken);
}
