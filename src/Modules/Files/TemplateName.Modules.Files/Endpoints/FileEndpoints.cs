using System.ComponentModel;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;
using Microsoft.OpenApi;
using TemplateName.Application.Common.Identity;
using TemplateName.Application.Common.Messaging;
using TemplateName.Application.Common.Pagination;
using TemplateName.Modules.Files.Application;
using TemplateName.Modules.Files.Application.Admin.Files.List;
using TemplateName.Modules.Files.Application.Files.Content;
using TemplateName.Modules.Files.Application.Files.Delete;
using TemplateName.Modules.Files.Application.Files.Get;
using TemplateName.Modules.Files.Application.Files.List;
using TemplateName.Modules.Files.Application.Files.Upload;
using TemplateName.Modules.Files.Domain.Files;
using TemplateName.SharedKernel;
using TemplateName.Web.Common.Results;
using TemplateName.Web.Common.Security;

namespace TemplateName.Modules.Files.Endpoints;

/// <summary>Maps <c>files</c> and <c>admin/files</c> under the host's <c>/api/v1</c> group.</summary>
internal static class FileEndpoints
{
    /// <summary>Room for the multipart boundaries, part headers and a few small fields on top of the largest file.</summary>
    internal const long MultipartOverheadBytes = 1024 * 1024;

    private const string MultipartFormData = "multipart/form-data";
    private const string FilePartName = "file";
    private const string OctetStream = "application/octet-stream";
    private const string ThumbnailEntityTagSuffix = ":thumb";
    private const string ContentDescription =
        "The stored bytes with the detected Content-Type, X-Content-Type-Options: nosniff, the checksum as the ETag "
        + "(If-None-Match answers 304) and Cache-Control: private, no-cache. A single byte range answers 206, a range past the end 416; "
        + "a malformed range, a range in another unit or several ranges get the whole file. "
        + "409 files.not_available while the file is Scanning or Quarantined.";

    private const string ThumbnailDescription =
        "The image's thumbnail (image/webp), inline, with the same nosniff, ETag, caching and Range handling as the content. "
        + "404 files.not_found when the file has no thumbnail; 409 files.not_available while it is Scanning or Quarantined.";

    private const string DeleteDescription =
        "Deletes the file for its owner or for a caller holding files.files.delete; the blobs are removed after the retention period. "
        + "404 files.not_found for anyone else, for a file that does not exist and for one that is already deleted.";

    private const string InlineDescription =
        "true to ask for Content-Disposition: inline; honoured only for an image, a video or a PDF document, otherwise the file is an attachment.";

    internal static IEndpointRouteBuilder MapFileEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("files")
            .WithTags("Files")
            .ProducesProblem(StatusCodes.Status401Unauthorized);

        // Any signed-in user may upload, with no permission: the quota and the rate limit bound abuse. RequireAuthorization() is what the
        // fallback policy enforces anyway; it also marks the operation with the Bearer requirement in the OpenAPI document. Not
        // WithIdempotency(): the idempotency middleware buffers and hashes the whole body, which would defeat streaming. A retry stores a
        // second file, which its owner can delete.
        group.MapPost("/", UploadAsync)
            .WithName("UploadFile")
            .RequireAuthorization()
            .RequireRateLimiting(RateLimitPolicies.FilesUpload)
            .AddOpenApiOperationTransformer(DescribeMultipartBodyAsync)
            .Produces<UploadFileResponse>(StatusCodes.Status201Created)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status413PayloadTooLarge)
            .ProducesProblem(StatusCodes.Status415UnsupportedMediaType)
            .ProducesProblem(StatusCodes.Status429TooManyRequests);

        // The reads need only a signed-in caller and answer for the caller's own files: another user's file, a deleted one and one that never
        // existed are the same files.not_found, never 403, so an id's existence is not disclosed.
        group.MapGet("/", ListAsync)
            .WithName("ListFiles")
            .RequireAuthorization()
            .Produces<CursorPage<FileListItemResponse>>()
            .ProducesValidationProblem();

        group.MapGet("/{id:guid}", GetByIdAsync)
            .WithName("GetFile")
            .RequireAuthorization()
            .Produces<FileResponse>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapGet("/{id:guid}/content", GetContentAsync)
            .WithName("GetFileContent")
            .WithDescription(ContentDescription)
            .RequireAuthorization()
            .Produces(StatusCodes.Status200OK, typeof(Stream), OctetStream)
            .Produces(StatusCodes.Status206PartialContent, typeof(Stream), OctetStream)
            .Produces(StatusCodes.Status304NotModified)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .Produces(StatusCodes.Status416RangeNotSatisfiable);

        group.MapGet("/{id:guid}/thumbnail", GetThumbnailAsync)
            .WithName("GetFileThumbnail")
            .WithDescription(ThumbnailDescription)
            .RequireAuthorization()
            .Produces(StatusCodes.Status200OK, typeof(Stream), "image/webp")
            .Produces(StatusCodes.Status206PartialContent, typeof(Stream), "image/webp")
            .Produces(StatusCodes.Status304NotModified)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .Produces(StatusCodes.Status416RangeNotSatisfiable);

        // The owner, or a holder of files.files.delete, deletes; the handler checks which, because the permission applies only to files the caller
        // does not own. Everyone else, a missing file and an already deleted one get the same 404 files.not_found, never 403.
        group.MapDelete("/{id:guid}", DeleteAsync)
            .WithName("DeleteFile")
            .WithDescription(DeleteDescription)
            .RequireAuthorization()
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status404NotFound);

        var admin = app.MapGroup("admin/files")
            .WithTags("Files")
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden);

        admin.MapGet("/", ListAllAsync)
            .WithName("ListAllFiles")
            .RequirePermission(FilesPermissions.View)
            .Produces<CursorPage<AdminFileListItemResponse>>()
            .ProducesValidationProblem();

        return app;
    }

    /// <summary>The largest request the upload endpoint reads: the largest per-kind limit plus <see cref="MultipartOverheadBytes"/>.</summary>
    internal static long UploadCeiling(FilesOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return options.Kinds.Values.Max(kind => kind.MaxBytes) + MultipartOverheadBytes;
    }

    /// <summary>
    /// Raises this request's body limit to <paramref name="ceiling"/> where the server lets it be changed (Kestrel and IIS, before the body
    /// is read); a server without the feature, or one whose limit is already fixed, is left alone. The global
    /// <c>Kestrel:Limits:MaxRequestBodySize</c> stays as it is for every other endpoint.
    /// </summary>
    internal static void ApplyBodyLimit(HttpContext context, long ceiling)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } feature)
        {
            feature.MaxRequestBodySize = ceiling;
        }
    }

    private static async Task<IResult> UploadAsync(
        HttpContext context,
        ICommandHandler<UploadFileCommand, UploadFileResponse> handler,
        IOptions<FilesOptions> options,
        CancellationToken cancellationToken)
    {
        // A declared length past the ceiling is refused before a byte is read; the handler still counts the bytes actually received.
        var ceiling = UploadCeiling(options.Value);
        if (context.Request.ContentLength > ceiling)
        {
            return Result.Failure(FileErrors.TooLarge).ToProblem();
        }

        ApplyBodyLimit(context, ceiling);

        try
        {
            var file = await MultipartUpload.ReadSingleFileAsync(context.Request, cancellationToken);
            if (file.IsFailure)
            {
                return Result.Failure(file.Error).ToProblem();
            }

            // Parts after the file are never read: checking for a second file part would mean reading past this one, which the handler
            // has already stored by then. The response is sent without them.
            var command = new UploadFileCommand(file.Value.Content, file.Value.FileName, file.Value.ContentType);
            var result = await handler.HandleAsync(command, cancellationToken);

            return result.IsSuccess
                ? TypedResults.Created($"/api/v1/files/{result.Value.Id}", result.Value)
                : result.ToProblem();
        }
        catch (InvalidDataException)
        {
            // The file part ended without its closing boundary; the handler has removed what it wrote.
            return Result.Failure(FileErrors.MalformedUpload).ToProblem();
        }
        catch (BadHttpRequestException exception) when (exception.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            // A body without Content-Length (chunked) that ran past the ceiling; the handler has removed what it wrote.
            return Result.Failure(FileErrors.TooLarge).ToProblem();
        }
    }

    private static async Task<IResult> ListAsync(
        [AsParameters] ListFilesRequest request,
        ICurrentUser currentUser,
        IQueryHandler<ListFilesQuery, CursorPage<FileListItemResponse>> handler,
        CancellationToken cancellationToken)
    {
        // The authorization policy only lets a signed-in user with an id through; without one, fail closed. The body-less 401 becomes the
        // localized http.401 problem in UseStatusCodePages.
        if (currentUser.UserId is not { } userId)
        {
            return TypedResults.Unauthorized();
        }

        var result = await handler.HandleAsync(new ListFilesQuery(userId, request.ToPage()), cancellationToken);

        return result.IsSuccess ? TypedResults.Ok(result.Value) : result.ToProblem();
    }

    private static async Task<IResult> GetByIdAsync(
        Guid id,
        ICurrentUser currentUser,
        IQueryHandler<GetFileQuery, FileResponse> handler,
        CancellationToken cancellationToken)
    {
        if (currentUser.UserId is not { } userId)
        {
            return TypedResults.Unauthorized();
        }

        var result = await handler.HandleAsync(new GetFileQuery(id, userId), cancellationToken);

        return result.IsSuccess ? TypedResults.Ok(result.Value) : result.ToProblem();
    }

    private static async Task<IResult> GetContentAsync(
        Guid id,
        [FromQuery(Name = "inline"), Description(InlineDescription)] bool? inline,
        HttpContext context,
        ICurrentUser currentUser,
        IQueryHandler<GetFileContentQuery, FileContent> handler,
        CancellationToken cancellationToken)
    {
        if (currentUser.UserId is not { } userId)
        {
            return TypedResults.Unauthorized();
        }

        var result = await handler.HandleAsync(new GetFileContentQuery(id, userId, Thumbnail: false), cancellationToken);
        if (result.IsFailure)
        {
            return result.ToProblem();
        }

        var file = result.Value;
        var showInline = inline == true && FileDownloads.MayBeShownInline(file.Kind, file.ContentType);
        return FileDownloads.Serve(context.Response, file, showInline, file.ChecksumSha256);
    }

    private static async Task<IResult> GetThumbnailAsync(
        Guid id,
        HttpContext context,
        ICurrentUser currentUser,
        IQueryHandler<GetFileContentQuery, FileContent> handler,
        CancellationToken cancellationToken)
    {
        if (currentUser.UserId is not { } userId)
        {
            return TypedResults.Unauthorized();
        }

        var result = await handler.HandleAsync(new GetFileContentQuery(id, userId, Thumbnail: true), cancellationToken);
        if (result.IsFailure)
        {
            return result.ToProblem();
        }

        // A thumbnail is an image, so it is always inline; its tag differs from the content's, whose checksum it shares.
        var file = result.Value;
        return FileDownloads.Serve(context.Response, file, inline: true, file.ChecksumSha256 + ThumbnailEntityTagSuffix);
    }

    private static async Task<IResult> DeleteAsync(
        Guid id,
        ICommandHandler<DeleteFileCommand> handler,
        CancellationToken cancellationToken)
    {
        var result = await handler.HandleAsync(new DeleteFileCommand(id), cancellationToken);

        return result.IsSuccess ? TypedResults.NoContent() : result.ToProblem();
    }

    private static async Task<IResult> ListAllAsync(
        [AsParameters] ListAllFilesRequest request,
        IQueryHandler<ListAllFilesQuery, CursorPage<AdminFileListItemResponse>> handler,
        CancellationToken cancellationToken)
    {
        var result = await handler.HandleAsync(new ListAllFilesQuery(request.OwnerUserId, request.Status, request.ToPage()), cancellationToken);

        return result.IsSuccess ? TypedResults.Ok(result.Value) : result.ToProblem();
    }

    /// <summary>Documents the body the endpoint reads itself: <c>multipart/form-data</c> with one binary part named <c>file</c>.</summary>
    private static Task DescribeMultipartBodyAsync(OpenApiOperation operation, OpenApiOperationTransformerContext context, CancellationToken cancellationToken)
    {
        operation.RequestBody = new OpenApiRequestBody
        {
            Required = true,
            Description = "One file part named \"file\"; its file name and content must be an allowed type. Text fields before it are ignored.",
            Content = new Dictionary<string, OpenApiMediaType>
            {
                [MultipartFormData] = new()
                {
                    Schema = new OpenApiSchema
                    {
                        Type = JsonSchemaType.Object,
                        Required = new HashSet<string> { FilePartName },
                        Properties = new Dictionary<string, IOpenApiSchema>
                        {
                            [FilePartName] = new OpenApiSchema { Type = JsonSchemaType.String, Format = "binary" },
                        },
                    },
                },
            },
        };

        return Task.CompletedTask;
    }
}
