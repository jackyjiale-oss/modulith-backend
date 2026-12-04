using TemplateName.Application.Common.Messaging;
using TemplateName.Modules.Files.Contracts;
using TemplateName.Modules.Files.Domain.Files.Events;

namespace TemplateName.Modules.Files.Application.Files.Delete;

/// <summary>
/// Run by the Files outbox after a delete is saved: publishes <see cref="FileDeletedIntegrationEvent"/> for the modules that attached the
/// file. The event's id and time are the outbox message's (ADR 0018), so a retry republishes the same id; a failed publish (a consumer
/// failed) throws, and the outbox retries. The delete raises the domain event once, so one event is published per delete.
/// </summary>
internal sealed class FileDeletedDomainEventHandler(
    IIntegrationEventPublisher publisher,
    IOutboxMessageContext messageContext) : IDomainEventHandler<FileDeletedDomainEvent>
{
    public Task HandleAsync(FileDeletedDomainEvent domainEvent, CancellationToken cancellationToken)
        => publisher.PublishAsync(
            new FileDeletedIntegrationEvent(messageContext.MessageId, messageContext.OccurredAt, domainEvent.FileId, domainEvent.OwnerUserId),
            cancellationToken);
}
