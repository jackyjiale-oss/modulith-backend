using NSubstitute;
using TemplateName.Application.Common.Messaging;
using TemplateName.Modules.Files.Application.Files.Delete;
using TemplateName.Modules.Files.Contracts;
using TemplateName.Modules.Files.Domain.Files.Events;

namespace TemplateName.UnitTests.Files.Delete;

/// <summary>The outbox handler that tells other modules a file was deleted: one integration event, carrying the outbox message's id and time.</summary>
public sealed class FileDeletedDomainEventHandlerTests
{
    [Fact]
    public async Task Publishes_one_event_with_the_outbox_message_id_and_time()
    {
        var publisher = Substitute.For<IIntegrationEventPublisher>();
        var messageContext = Substitute.For<IOutboxMessageContext>();
        var messageId = Guid.NewGuid();
        var occurredAt = new DateTimeOffset(2026, 12, 4, 9, 30, 0, TimeSpan.Zero);
        messageContext.MessageId.Returns(messageId);
        messageContext.OccurredAt.Returns(occurredAt);
        FileDeletedIntegrationEvent? published = null;
        await publisher.PublishAsync(Arg.Do<FileDeletedIntegrationEvent>(integrationEvent => published = integrationEvent), Arg.Any<CancellationToken>());
        var sut = new FileDeletedDomainEventHandler(publisher, messageContext);
        var fileId = Guid.NewGuid();
        var ownerId = Guid.NewGuid();

        await sut.HandleAsync(new FileDeletedDomainEvent(fileId, ownerId), TestContext.Current.CancellationToken);

        published.ShouldBe(new FileDeletedIntegrationEvent(messageId, occurredAt, fileId, ownerId));
        await publisher.Received(1).PublishAsync(Arg.Any<FileDeletedIntegrationEvent>(), Arg.Any<CancellationToken>());
    }
}
