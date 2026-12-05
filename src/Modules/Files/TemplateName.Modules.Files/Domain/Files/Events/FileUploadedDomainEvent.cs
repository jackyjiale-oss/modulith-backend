using TemplateName.SharedKernel;

namespace TemplateName.Modules.Files.Domain.Files.Events;

internal sealed record FileUploadedDomainEvent(Guid FileId) : IDomainEvent;
