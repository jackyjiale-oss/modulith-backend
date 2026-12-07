namespace TemplateName.Modules.Files.Application.Processing;

/// <summary>
/// A video's poster could not be made (the program is missing, crashed, timed out or gave no usable frame). It is not fatal: the video
/// stays <c>Available</c> without a thumbnail.
/// </summary>
internal sealed class VideoPosterException(string message, Exception? innerException = null) : Exception(message, innerException);
