using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;
using Microsoft.OpenApi;
using TemplateName.Application.Common.Messaging;
using TemplateName.Modules.Files.Application;
using TemplateName.Modules.Files.Application.Files.Upload;
using TemplateName.Modules.Files.Domain.Files;
using TemplateName.SharedKernel;
using TemplateName.Web.Common.Results;
using TemplateName.Web.Common.Security;

namespace TemplateName.Modules.Files.Endpoints;

/// <summary>Maps <c>files</c> under the host's <c>/api/v1</c> group.</summary>
internal static class FileEndpoints
{
    /// <summary>Room for the multipart boundaries, part headers and a few small fields on top of the largest file.</summary>
    internal const long MultipartOverheadBytes = 1024 * 1024;

    private const string MultipartFormData = "multipart/form-data";
    private const string FilePartName = "file";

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
