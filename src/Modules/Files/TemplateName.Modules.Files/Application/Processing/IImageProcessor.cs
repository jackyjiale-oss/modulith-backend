namespace TemplateName.Modules.Files.Application.Processing;

/// <summary>
/// An image made safe to store: the bytes to keep under the file's key, a thumbnail in <see cref="IImageProcessor.ThumbnailContentType"/>,
/// and the dimensions as displayed (after any EXIF orientation is applied). The caller disposes both streams.
/// </summary>
internal sealed record ImageResult(Stream Reencoded, Stream Thumbnail, int Width, int Height);

/// <summary>
/// Re-encodes uploaded images (spec "Upload flow", step 5): the dimensions are read from the header and checked against
/// <c>Files:Images:MaxPixels</c> before any decode, the pixels are decoded into sRGB (converted from any embedded profile) with the EXIF
/// orientation applied and encoded afresh in the same format, which drops EXIF, XMP, the original ICC profile, comments and anything after
/// the image's end, and a thumbnail is made at <c>Files:Images:ThumbnailLongEdge</c>. A GIF is kept as uploaded (only its first frame is
/// decoded, to prove it is an image and make the thumbnail), so its metadata and any trailing bytes are not stripped. An animated WebP or
/// APNG is flattened to its first frame; only a GIF keeps its animation. Re-encoding can make a file larger (a palette PNG becomes RGBA, a
/// lossless WebP becomes lossy), so the stored size may exceed the kind's <c>MaxBytes</c>, which is checked only at upload.
/// </summary>
internal interface IImageProcessor
{
    /// <summary>The media type of every thumbnail.</summary>
    string ThumbnailContentType { get; }

    /// <summary>
    /// Processes <paramref name="source"/>, whose sniffed type is <paramref name="sniffedContentType"/>. Returns <see langword="null"/>
    /// when the header claims more pixels than the cap (nothing is decoded) and throws <see cref="ImageProcessingException"/> when the
    /// bytes are not a decodable image of a supported type.
    /// </summary>
    Task<ImageResult?> ReencodeAsync(Stream source, string sniffedContentType, CancellationToken cancellationToken);
}
