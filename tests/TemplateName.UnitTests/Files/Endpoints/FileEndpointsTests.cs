using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using TemplateName.Modules.Files.Application;
using TemplateName.Modules.Files.Domain.Files;
using TemplateName.Modules.Files.Endpoints;

namespace TemplateName.UnitTests.Files.Endpoints;

public sealed class FileEndpointsTests
{
    [Fact]
    public void The_upload_ceiling_is_the_largest_kind_plus_the_multipart_overhead()
    {
        var options = new FilesOptions
        {
            Kinds =
            {
                [FileKind.Image] = new FileKindOptions { MaxBytes = 10 },
                [FileKind.Document] = new FileKindOptions { MaxBytes = 30 },
                [FileKind.Video] = new FileKindOptions { MaxBytes = 20 },
            },
        };

        FileEndpoints.UploadCeiling(options).ShouldBe(30 + FileEndpoints.MultipartOverheadBytes);
    }

    [Fact]
    public void Raises_the_request_body_limit_when_the_server_allows_it()
    {
        var feature = new BodySizeFeature { MaxRequestBodySize = 10_485_760 };
        var context = new DefaultHttpContext();
        context.Features.Set<IHttpMaxRequestBodySizeFeature>(feature);

        FileEndpoints.ApplyBodyLimit(context, 600_000_000);

        feature.MaxRequestBodySize.ShouldBe(600_000_000);
    }

    [Fact]
    public void Leaves_a_read_only_limit_alone()
    {
        var feature = new BodySizeFeature { MaxRequestBodySize = 10_485_760, IsReadOnly = true };
        var context = new DefaultHttpContext();
        context.Features.Set<IHttpMaxRequestBodySizeFeature>(feature);

        FileEndpoints.ApplyBodyLimit(context, 600_000_000);

        feature.MaxRequestBodySize.ShouldBe(10_485_760);
    }

    [Fact]
    public void Does_nothing_without_the_feature()
        => Should.NotThrow(() => FileEndpoints.ApplyBodyLimit(new DefaultHttpContext(), 600_000_000));

    private sealed class BodySizeFeature : IHttpMaxRequestBodySizeFeature
    {
        private long? _maxRequestBodySize;

        public bool IsReadOnly { get; init; }

        public long? MaxRequestBodySize
        {
            get => _maxRequestBodySize;
            set
            {
                if (IsReadOnly)
                {
                    throw new InvalidOperationException("The limit is read-only.");
                }

                _maxRequestBodySize = value;
            }
        }
    }
}
