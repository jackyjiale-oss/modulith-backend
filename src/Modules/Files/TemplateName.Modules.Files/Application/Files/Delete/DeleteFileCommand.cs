using TemplateName.Application.Common.Messaging;

namespace TemplateName.Modules.Files.Application.Files.Delete;

/// <summary>Deletes <paramref name="FileId"/> for the caller: its owner, or a holder of <c>files.files.delete</c>.</summary>
internal sealed record DeleteFileCommand(Guid FileId) : ICommand;
