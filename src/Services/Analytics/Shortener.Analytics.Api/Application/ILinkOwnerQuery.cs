using Shortener.Analytics.Api.Domain;

namespace Shortener.Analytics.Api.Application;

/// <summary>Reads link ownership state projected from <c>LinkCreated</c> and <c>LinkDeleted</c> events.</summary>
public interface ILinkOwnerQuery
{
    /// <summary>Gets the ownership record for a link by its short code.</summary>
    /// <param name="code">The short code to look up.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>
    /// The <see cref="LinkOwner"/> record (which may represent a deleted tombstone),
    /// or <see langword="null"/> if the code has no recorded ownership state (either
    /// the link predates auth or no event has arrived yet).
    /// </returns>
    Task<LinkOwner?> GetOwnerAsync(string code, CancellationToken cancellationToken);
}
