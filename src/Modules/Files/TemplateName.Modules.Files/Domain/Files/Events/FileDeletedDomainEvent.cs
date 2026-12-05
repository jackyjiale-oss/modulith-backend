using TemplateName.SharedKernel;

namespace TemplateName.Modules.Files.Domain.Files.Events;

internal sealed record FileDeletedDomainEvent(Guid FileId, Guid OwnerUserId) : IDomainEvent;
