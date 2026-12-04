using TemplateName.SharedKernel;

namespace TemplateName.Modules.Files.Contracts;

/// <summary>
/// A file was deleted (by its owner or an administrator). A module that attached it should stop showing it; the blob is reclaimed after the
/// retention period, and the file can no longer be found through <see cref="IFileDirectory"/> or the Files endpoints.
/// </summary>
/// <param name="Id">The Files outbox message id of the domain event behind it; the same on every republish, so a consumer inbox recognizes a retry.</param>
/// <param name="OccurredAt">When the file was deleted (UTC).</param>
/// <param name="FileId">The deleted file.</param>
/// <param name="OwnerUserId">The user who owned it, whoever deleted it.</param>
public sealed record FileDeletedIntegrationEvent(Guid Id, DateTimeOffset OccurredAt, Guid FileId, Guid OwnerUserId) : IIntegrationEvent;
