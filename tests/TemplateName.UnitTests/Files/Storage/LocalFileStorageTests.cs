using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using TemplateName.Modules.Files;
using TemplateName.Modules.Files.Application;
using TemplateName.Modules.Files.Application.Abstractions;
using TemplateName.Modules.Files.Infrastructure.Storage;

namespace TemplateName.UnitTests.Files.Storage;

public sealed class LocalFileStorageTests : IDisposable
{
    private readonly string _parent = Path.Combine(Path.GetTempPath(), "files-storage-" + Guid.NewGuid().ToString("N"));
    private readonly string _root;
    private readonly LocalFileStorage _storage;

    public LocalFileStorageTests()
    {
        _root = Path.Combine(_parent, "store");
        Directory.CreateDirectory(_root);
        _storage = StorageAt(_root);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        if (Directory.Exists(_parent))
        {
            Directory.Delete(_parent, recursive: true);
        }
    }

    [Fact]
    public async Task Writing_then_reading_returns_the_bytes()
    {
        var key = FileStorageKeys.NewTemporary();

        await _storage.WriteAsync(key, new MemoryStream([1, 2, 3, 4]), Ct);

        await using var read = await _storage.OpenReadAsync(key, Ct);
        (await ReadAll(read)).ShouldBe([1, 2, 3, 4]);
    }

    [Fact]
    public async Task Writing_to_a_final_key_creates_the_year_and_month_folders()
    {
        var key = FileStorageKeys.NewFinal(new DateTimeOffset(2026, 12, 4, 10, 0, 0, TimeSpan.Zero));

        await _storage.WriteAsync(key, new MemoryStream([9]), Ct);

        key.ShouldStartWith("2026/12/");
        File.Exists(Path.Combine(_root, "2026", "12", key[8..])).ShouldBeTrue();
    }

    [Fact]
    public async Task Writing_to_an_existing_key_replaces_it()
    {
        var key = FileStorageKeys.NewTemporary();
        await _storage.WriteAsync(key, new MemoryStream([1, 1, 1, 1, 1]), Ct);

        await _storage.WriteAsync(key, new MemoryStream([2]), Ct);

        await using var read = await _storage.OpenReadAsync(key, Ct);
        (await ReadAll(read)).ShouldBe([2]);
    }

    [Fact]
    public async Task Writing_leaves_only_the_blob_in_the_root()
    {
        var key = FileStorageKeys.NewTemporary();

        await _storage.WriteAsync(key, new MemoryStream([1, 2, 3]), Ct);

        Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories).ToArray()
            .ShouldBe([Path.Combine(_root, "tmp", key[4..])]);
    }

    [Fact]
    public async Task A_missing_root_is_created_by_the_first_write()
    {
        var missing = Path.Combine(_parent, "not", "there", "yet");
        var storage = StorageAt(missing);
        var key = FileStorageKeys.NewTemporary();

        await storage.WriteAsync(key, new MemoryStream([7]), Ct);

        await using var read = await storage.OpenReadAsync(key, Ct);
        (await ReadAll(read)).ShouldBe([7]);
    }

    [Fact]
    public async Task Reading_a_missing_key_throws_FileNotFound()
    {
        await Should.ThrowAsync<FileNotFoundException>(() => _storage.OpenReadAsync(FileStorageKeys.NewTemporary(), Ct));
        await Should.ThrowAsync<FileNotFoundException>(() => _storage.OpenReadAsync(FileStorageKeys.NewFinal(DateTimeOffset.UtcNow), Ct));
    }

    [Fact]
    public async Task A_reader_survives_a_concurrent_delete()
    {
        var key = FileStorageKeys.NewTemporary();
        await _storage.WriteAsync(key, new MemoryStream([1, 2, 3]), Ct);
        await using var read = await _storage.OpenReadAsync(key, Ct);

        await _storage.DeleteAsync(key, Ct);

        (await ReadAll(read)).ShouldBe([1, 2, 3]);
    }

    [Fact]
    public async Task Moving_relocates_the_blob_and_removes_the_source()
    {
        var from = FileStorageKeys.NewTemporary();
        var to = FileStorageKeys.NewFinal(new DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero));
        await _storage.WriteAsync(from, new MemoryStream([5, 6]), Ct);

        await _storage.MoveAsync(from, to, Ct);

        await Should.ThrowAsync<FileNotFoundException>(() => _storage.OpenReadAsync(from, Ct));
        await using var read = await _storage.OpenReadAsync(to, Ct);
        (await ReadAll(read)).ShouldBe([5, 6]);
    }

    [Fact]
    public async Task Moving_never_overwrites_an_existing_target()
    {
        var from = FileStorageKeys.NewTemporary();
        var to = FileStorageKeys.NewFinal(new DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero));
        await _storage.WriteAsync(from, new MemoryStream([1]), Ct);
        await _storage.WriteAsync(to, new MemoryStream([2]), Ct);

        await Should.ThrowAsync<IOException>(() => _storage.MoveAsync(from, to, Ct));

        await using var target = await _storage.OpenReadAsync(to, Ct);
        (await ReadAll(target)).ShouldBe([2]);
        await using var source = await _storage.OpenReadAsync(from, Ct);
        (await ReadAll(source)).ShouldBe([1]);
    }

    [Fact]
    public async Task Moving_a_missing_source_throws_FileNotFound()
    {
        await Should.ThrowAsync<FileNotFoundException>(
            () => _storage.MoveAsync(FileStorageKeys.NewTemporary(), FileStorageKeys.NewFinal(DateTimeOffset.UtcNow), Ct));
    }

    [Fact]
    public async Task Deleting_removes_the_blob_and_deleting_a_missing_key_is_a_no_op()
    {
        var key = FileStorageKeys.NewTemporary();
        await _storage.WriteAsync(key, new MemoryStream([1]), Ct);

        await _storage.DeleteAsync(key, Ct);
        await Should.NotThrowAsync(() => _storage.DeleteAsync(key, Ct));
        await Should.NotThrowAsync(() => _storage.DeleteAsync(FileStorageKeys.NewFinal(DateTimeOffset.UtcNow), Ct));

        await Should.ThrowAsync<FileNotFoundException>(() => _storage.OpenReadAsync(key, Ct));
    }

    [Fact]
    public async Task Two_different_keys_can_be_written_at_the_same_time()
    {
        var first = FileStorageKeys.NewTemporary();
        var second = FileStorageKeys.NewTemporary();
        var bytesA = new byte[200_000];
        var bytesB = new byte[200_000];
        Array.Fill(bytesA, (byte)1);
        Array.Fill(bytesB, (byte)2);

        await Task.WhenAll(
            _storage.WriteAsync(first, new MemoryStream(bytesA), Ct),
            _storage.WriteAsync(second, new MemoryStream(bytesB), Ct));

        await using var readA = await _storage.OpenReadAsync(first, Ct);
        await using var readB = await _storage.OpenReadAsync(second, Ct);
        (await ReadAll(readA)).ShouldBe(bytesA);
        (await ReadAll(readB)).ShouldBe(bytesB);
    }

    [Fact]
    public async Task A_write_cancelled_midway_leaves_no_final_file_and_no_stray_file()
    {
        var key = FileStorageKeys.NewTemporary();
        using var cancellation = new CancellationTokenSource();
        await using var slow = new CancellingStream(cancellation);

        await Should.ThrowAsync<OperationCanceledException>(() => _storage.WriteAsync(key, slow, cancellation.Token));

        File.Exists(Path.Combine(_root, "tmp", key[4..])).ShouldBeFalse();
        Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_write_whose_source_fails_leaves_the_previous_blob_intact()
    {
        var key = FileStorageKeys.NewTemporary();
        await _storage.WriteAsync(key, new MemoryStream([4, 2]), Ct);

        await Should.ThrowAsync<InvalidOperationException>(() => _storage.WriteAsync(key, new FailingStream(), Ct));

        await using var read = await _storage.OpenReadAsync(key, Ct);
        (await ReadAll(read)).ShouldBe([4, 2]);
        Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories).Count().ShouldBe(1);
    }

    [Theory]
    [InlineData("../x")]
    [InlineData("/etc/x")]
    [InlineData("C:\\x")]
    [InlineData("C:/x")]
    [InlineData("tmp/../../x")]
    [InlineData("tmp/..")]
    [InlineData("..")]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("tmp")]
    [InlineData("tmp/")]
    [InlineData("tmp//0b0c3f4a-1c2d-4e5f-8a9b-0c1d2e3f4a5b")]
    [InlineData("/tmp/0b0c3f4a-1c2d-4e5f-8a9b-0c1d2e3f4a5b")]
    [InlineData("tmp\\0b0c3f4a-1c2d-4e5f-8a9b-0c1d2e3f4a5b")]
    [InlineData("tmp/NOT-A-GUID")]
    [InlineData("tmp/CON")]
    [InlineData("tmp/0b0c3f4a-1c2d-4e5f-8a9b-0c1d2e3f4a5b.")]
    [InlineData("tmp/0b0c3f4a-1c2d-4e5f-8a9b-0c1d2e3f4a5b ")]
    [InlineData("tmp/0b0c3f4a-1c2d-4e5f-8a9b-0c1d2e3f4a5b\n")]
    [InlineData("tmp/0b0c3f4a-1c2d-4e5f-8a9b-0c1d2e3f4a5b.png")]
    [InlineData("tmp/0B0C3F4A-1C2D-4E5F-8A9B-0C1D2E3F4A5B")]
    [InlineData("tmp/0b0c3f4a1c2d4e5f8a9b0c1d2e3f4a5b")]
    [InlineData("tmp/0b0c3f4a-1c2d-4e5f-8a9b-0c1d2e3f4a5b/x")]
    [InlineData("2026/13/0b0c3f4a-1c2d-4e5f-8a9b-0c1d2e3f4a5b")]
    [InlineData("2026/00/0b0c3f4a-1c2d-4e5f-8a9b-0c1d2e3f4a5b")]
    [InlineData("2026/1/0b0c3f4a-1c2d-4e5f-8a9b-0c1d2e3f4a5b")]
    [InlineData("26/12/0b0c3f4a-1c2d-4e5f-8a9b-0c1d2e3f4a5b")]
    [InlineData("2026/12")]
    [InlineData("2026/12/")]
    [InlineData("2026/12/../../x")]
    [InlineData("2026\\12\\0b0c3f4a-1c2d-4e5f-8a9b-0c1d2e3f4a5b")]
    [InlineData("other/0b0c3f4a-1c2d-4e5f-8a9b-0c1d2e3f4a5b")]
    [InlineData("\u0662\u0660\u0662\u0666/12/0b0c3f4a-1c2d-4e5f-8a9b-0c1d2e3f4a5b")]
    public async Task A_key_outside_the_two_key_shapes_is_refused_by_every_operation(string key)
    {
        var valid = FileStorageKeys.NewTemporary();
        await _storage.WriteAsync(valid, new MemoryStream([1]), Ct);

        await Should.ThrowAsync<ArgumentException>(() => _storage.WriteAsync(key, new MemoryStream([1]), Ct));
        await Should.ThrowAsync<ArgumentException>(() => _storage.OpenReadAsync(key, Ct));
        await Should.ThrowAsync<ArgumentException>(() => _storage.DeleteAsync(key, Ct));
        await Should.ThrowAsync<ArgumentException>(() => _storage.MoveAsync(key, FileStorageKeys.NewFinal(DateTimeOffset.UtcNow), Ct));
        await Should.ThrowAsync<ArgumentException>(() => _storage.MoveAsync(valid, key, Ct));

        File.Exists(Path.Combine(_parent, "x")).ShouldBeFalse();
        Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories).Count().ShouldBe(1);
    }

    [Fact]
    public async Task TryGetPath_returns_the_file_inside_the_root()
    {
        var key = FileStorageKeys.NewFinal(new DateTimeOffset(2026, 12, 4, 10, 0, 0, TimeSpan.Zero));
        await _storage.WriteAsync(key, new MemoryStream([3, 1, 4, 1, 5]), Ct);

        _storage.TryGetPath(key, out var path).ShouldBeTrue();

        Path.IsPathFullyQualified(path).ShouldBeTrue();
        File.Exists(path).ShouldBeTrue();
        path.ShouldStartWith(_root + Path.DirectorySeparatorChar);
        (await File.ReadAllBytesAsync(path, Ct)).ShouldBe([3, 1, 4, 1, 5]);
    }

    [Fact]
    public async Task A_tmp_key_that_exists_resolves()
    {
        var key = FileStorageKeys.NewTemporary();
        await _storage.WriteAsync(key, new MemoryStream([8]), Ct);

        _storage.TryGetPath(key, out var path).ShouldBeTrue();

        path.ShouldBe(Path.Combine(_root, "tmp", key[4..]));
    }

    [Fact]
    public void TryGetPath_is_false_for_a_missing_file()
    {
        _storage.TryGetPath(FileStorageKeys.NewTemporary(), out var temporary).ShouldBeFalse();
        _storage.TryGetPath(FileStorageKeys.NewFinal(DateTimeOffset.UtcNow), out var final).ShouldBeFalse();

        temporary.ShouldBeEmpty();
        final.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("../x")]
    [InlineData("/etc/x")]
    [InlineData("C:\\x")]
    [InlineData("C:/x")]
    [InlineData("tmp/../../x")]
    [InlineData("tmp/..")]
    [InlineData("..")]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("tmp")]
    [InlineData("tmp/")]
    [InlineData("tmp//0b0c3f4a-1c2d-4e5f-8a9b-0c1d2e3f4a5b")]
    [InlineData("/tmp/0b0c3f4a-1c2d-4e5f-8a9b-0c1d2e3f4a5b")]
    [InlineData("tmp\\0b0c3f4a-1c2d-4e5f-8a9b-0c1d2e3f4a5b")]
    [InlineData("tmp/NOT-A-GUID")]
    [InlineData("tmp/CON")]
    [InlineData("tmp/0b0c3f4a-1c2d-4e5f-8a9b-0c1d2e3f4a5b.")]
    [InlineData("tmp/0b0c3f4a-1c2d-4e5f-8a9b-0c1d2e3f4a5b ")]
    [InlineData("tmp/0b0c3f4a-1c2d-4e5f-8a9b-0c1d2e3f4a5b\n")]
    [InlineData("tmp/0b0c3f4a-1c2d-4e5f-8a9b-0c1d2e3f4a5b\0")]
    [InlineData("tmp/0b0c3f4a-1c2d-4e5f-8a9b-0c1d2e3f4a5b.png")]
    [InlineData("tmp/0B0C3F4A-1C2D-4E5F-8A9B-0C1D2E3F4A5B")]
    [InlineData("tmp/0b0c3f4a1c2d4e5f8a9b0c1d2e3f4a5b")]
    [InlineData("tmp/0b0c3f4a-1c2d-4e5f-8a9b-0c1d2e3f4a5b/x")]
    [InlineData("2026/13/0b0c3f4a-1c2d-4e5f-8a9b-0c1d2e3f4a5b")]
    [InlineData("2026/12/../../x")]
    [InlineData("2026\\12\\0b0c3f4a-1c2d-4e5f-8a9b-0c1d2e3f4a5b")]
    [InlineData("other/0b0c3f4a-1c2d-4e5f-8a9b-0c1d2e3f4a5b")]
    [InlineData(".partial/0b0c3f4a-1c2d-4e5f-8a9b-0c1d2e3f4a5b")]
    [InlineData("\u0662\u0660\u0662\u0666/12/0b0c3f4a-1c2d-4e5f-8a9b-0c1d2e3f4a5b")]
    public async Task TryGetPath_is_false_for_hostile_keys(string key)
    {
        // Real files exist where a weak check could be tricked into pointing: a partial, a stray file in the root and one outside it.
        Directory.CreateDirectory(Path.Combine(_root, ".partial"));
        await File.WriteAllBytesAsync(Path.Combine(_root, ".partial", "0b0c3f4a-1c2d-4e5f-8a9b-0c1d2e3f4a5b"), [1], Ct);
        await File.WriteAllBytesAsync(Path.Combine(_root, "x"), [1], Ct);
        await File.WriteAllBytesAsync(Path.Combine(_parent, "x"), [1], Ct);

        _storage.TryGetPath(key, out var path).ShouldBeFalse();

        path.ShouldBeEmpty();
    }

    [Fact]
    public void TryGetPath_is_false_for_a_null_key()
    {
        _storage.TryGetPath(null!, out var path).ShouldBeFalse();

        path.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(300)]
    [InlineData(5000)]
    [InlineData(70000)]
    public void TryGetPath_never_throws_for_very_long_keys(int length)
    {
        var tooLong = new string('a', length);

        Should.NotThrow(() => _storage.TryGetPath(tooLong, out _).ShouldBeFalse());
        Should.NotThrow(() => _storage.TryGetPath("tmp/" + tooLong, out _).ShouldBeFalse());
        Should.NotThrow(() => _storage.TryGetPath("2026/12/" + tooLong, out _).ShouldBeFalse());
    }

    [Theory]
    [InlineData("tmp/<>|\"?*:")]
    [InlineData("tmp/\u0001\u001f")]
    [InlineData("a\0b")]
    [InlineData("\0")]
    [InlineData("tmp/\ud800")]
    [InlineData("tmp/\u202e\u0000")]
    [InlineData("\u00e9\u4e2d\u6587/\U0001F600")]
    [InlineData("\\\\server\\share\\x")]
    [InlineData("\\\\?\\C:\\x")]
    [InlineData("tmp/\u00ad0b0c3f4a-1c2d-4e5f-8a9b-0c1d2e3f4a5b")]
    public void TryGetPath_never_throws(string key)
    {
        Should.NotThrow(() => _storage.TryGetPath(key, out _).ShouldBeFalse());
    }

    [Fact]
    public void The_same_storage_instance_serves_both_interfaces()
    {
        var services = new ServiceCollection();
        FilesModule.AddStorage(services, new ConfigurationBuilder().Build());
        services.AddSingleton(Options.Create(new FilesOptions { Local = new LocalStorageOptions { RootPath = _root } }));
        services.AddSingleton<IHostEnvironment>(Environment("Production"));
        using var provider = services.BuildServiceProvider();

        var storage = provider.GetRequiredService<IFileStorage>();
        var resolver = provider.GetRequiredService<ILocalFilePathResolver>();

        resolver.ShouldBeSameAs(storage);
        storage.ShouldBeOfType<LocalFileStorage>();
        provider.GetRequiredService<IFileStorage>().ShouldBeSameAs(storage);
    }

    [Fact]
    public async Task A_null_key_or_content_is_refused()
    {
        await Should.ThrowAsync<ArgumentNullException>(() => _storage.WriteAsync(null!, new MemoryStream(), Ct));
        await Should.ThrowAsync<ArgumentNullException>(() => _storage.WriteAsync(FileStorageKeys.NewTemporary(), null!, Ct));
    }

    [Theory]
    [InlineData("..")]
    [InlineData("../store")]
    [InlineData("/")]
    [InlineData("C:\\")]
    [InlineData("tmp/..")]
    [InlineData("tmp/x")]
    [InlineData("2026/13")]
    [InlineData("2026/12/x")]
    [InlineData("other")]
    [InlineData("")]
    public async Task A_prefix_outside_the_prefix_shapes_is_refused(string prefix)
    {
        await Should.ThrowAsync<ArgumentException>(async () =>
        {
            await foreach (var key in _storage.ListOlderThanAsync(prefix, DateTimeOffset.UtcNow, Ct))
            {
                key.ShouldNotBeNull();
            }
        });
    }

    [Fact]
    public async Task Listing_returns_only_the_older_keys_under_the_prefix()
    {
        var cutoff = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        var oldTemp = FileStorageKeys.NewTemporary();
        var freshTemp = FileStorageKeys.NewTemporary();
        var oldFinal = FileStorageKeys.NewFinal(new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero));
        foreach (var key in new[] { oldTemp, freshTemp, oldFinal })
        {
            await _storage.WriteAsync(key, new MemoryStream([1]), Ct);
        }

        File.SetLastWriteTimeUtc(Path.Combine(_root, "tmp", oldTemp[4..]), cutoff.UtcDateTime.AddHours(-1));
        File.SetLastWriteTimeUtc(Path.Combine(_root, "tmp", freshTemp[4..]), cutoff.UtcDateTime.AddHours(1));
        File.SetLastWriteTimeUtc(Path.Combine(_root, "2026", "05", oldFinal[8..]), cutoff.UtcDateTime.AddDays(-30));

        (await List("tmp", cutoff)).ShouldBe([oldTemp]);
        (await List("2026", cutoff)).ShouldBe([oldFinal]);
        (await List("2026/05", cutoff)).ShouldBe([oldFinal]);
        (await List("2026/06", cutoff)).ShouldBeEmpty();
        (await List("2025", cutoff)).ShouldBeEmpty();
    }

    [Fact]
    public async Task Listing_ignores_files_that_are_not_in_one_of_the_two_key_shapes()
    {
        var cutoff = DateTimeOffset.UtcNow.AddDays(1);
        var key = FileStorageKeys.NewTemporary();
        await _storage.WriteAsync(key, new MemoryStream([1]), Ct);
        Directory.CreateDirectory(Path.Combine(_root, "tmp", "nested"));
        await File.WriteAllBytesAsync(Path.Combine(_root, "tmp", "readme.txt"), [1], Ct);
        await File.WriteAllBytesAsync(Path.Combine(_root, "tmp", "nested", Guid.NewGuid().ToString()), [1], Ct);
        await File.WriteAllBytesAsync(Path.Combine(_root, "tmp", Guid.NewGuid().ToString() + ".png"), [1], Ct);
        Directory.CreateDirectory(Path.Combine(_root, "2026", "xx"));
        await File.WriteAllBytesAsync(Path.Combine(_root, "2026", "xx", Guid.NewGuid().ToString()), [1], Ct);

        (await List("tmp", cutoff)).ShouldBe([key]);
        (await List("2026", cutoff)).ShouldBeEmpty();
    }

    [Fact]
    public async Task Listing_a_prefix_whose_folder_does_not_exist_yields_nothing()
    {
        (await List("tmp", DateTimeOffset.UtcNow.AddDays(1))).ShouldBeEmpty();
    }

    [Fact]
    public async Task Listing_honours_cancellation()
    {
        await _storage.WriteAsync(FileStorageKeys.NewTemporary(), new MemoryStream([1]), Ct);
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(async () =>
        {
            await foreach (var key in _storage.ListOlderThanAsync("tmp", DateTimeOffset.UtcNow.AddDays(1), cancellation.Token))
            {
                key.ShouldNotBeNull();
            }
        });
    }

    [Fact]
    public void Generated_keys_are_guid_based_and_a_client_file_name_never_reaches_a_path()
    {
        var now = new DateTimeOffset(2026, 12, 4, 23, 59, 0, TimeSpan.Zero);

        var temporary = FileStorageKeys.NewTemporary();
        var final = FileStorageKeys.NewFinal(now);

        temporary.ShouldStartWith("tmp/");
        Guid.TryParseExact(temporary[4..], "D", out _).ShouldBeTrue();
        final.ShouldStartWith("2026/12/");
        Guid.TryParseExact(final[8..], "D", out _).ShouldBeTrue();
        FileStorageKeys.NewTemporary().ShouldNotBe(temporary);

        FileStorageKeys.IsKey(temporary).ShouldBeTrue();
        FileStorageKeys.IsKey(final).ShouldBeTrue();
        foreach (var hostile in new[] { "CON", "..\\..\\evil.exe", "aux.png", "NUL", "report.pdf " })
        {
            FileStorageKeys.IsKey(hostile).ShouldBeFalse();
            FileStorageKeys.IsKey("tmp/" + hostile).ShouldBeFalse();
        }
    }

    [Fact]
    public void The_final_key_uses_the_universal_time_of_the_instant()
    {
        var justAfterMidnightInKualaLumpur = new DateTimeOffset(2027, 1, 1, 0, 30, 0, TimeSpan.FromHours(8));

        FileStorageKeys.NewFinal(justAfterMidnightInKualaLumpur).ShouldStartWith("2026/12/");
    }

    [Fact]
    public async Task Purging_partials_deletes_only_the_older_files_in_the_partial_folder()
    {
        var cutoff = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        var partials = Path.Combine(_root, ".partial");
        Directory.CreateDirectory(partials);
        var oldPartial = Path.Combine(partials, Guid.NewGuid().ToString("N"));
        var freshPartial = Path.Combine(partials, Guid.NewGuid().ToString("N"));
        await File.WriteAllBytesAsync(oldPartial, [1], Ct);
        await File.WriteAllBytesAsync(freshPartial, [1], Ct);
        File.SetLastWriteTimeUtc(oldPartial, cutoff.UtcDateTime.AddSeconds(-1));
        File.SetLastWriteTimeUtc(freshPartial, cutoff.UtcDateTime.AddHours(1));

        // Old files everywhere else in the root are not the purge's business: a temporary blob, a final blob and a stray file.
        var oldTemp = FileStorageKeys.NewTemporary();
        var oldFinal = FileStorageKeys.NewFinal(cutoff.AddMonths(-1));
        await _storage.WriteAsync(oldTemp, new MemoryStream([1]), Ct);
        await _storage.WriteAsync(oldFinal, new MemoryStream([1]), Ct);
        var stray = Path.Combine(_root, "stray.bin");
        await File.WriteAllBytesAsync(stray, [1], Ct);
        var others = new[] { Path.Combine(_root, oldTemp), Path.Combine(_root, oldFinal), stray };
        foreach (var path in others)
        {
            File.SetLastWriteTimeUtc(path, cutoff.UtcDateTime.AddDays(-30));
        }

        var purged = await _storage.PurgePartialsAsync(cutoff, Ct);

        purged.ShouldBe(1);
        File.Exists(oldPartial).ShouldBeFalse();
        File.Exists(freshPartial).ShouldBeTrue();
        others.ShouldAllBe(path => File.Exists(path));
    }

    [Fact]
    public async Task Purging_partials_without_a_partial_folder_does_nothing()
    {
        (await _storage.PurgePartialsAsync(DateTimeOffset.UtcNow.AddDays(1), Ct)).ShouldBe(0);
        (await StorageAt(Path.Combine(_parent, "not", "there")).PurgePartialsAsync(DateTimeOffset.UtcNow.AddDays(1), Ct)).ShouldBe(0);
    }

    [Fact]
    public void An_unset_root_is_refused_outside_Development_and_Testing()
    {
        var options = Options.Create(new FilesOptions());

        Should.Throw<InvalidOperationException>(() => new LocalFileStorage(options, Environment("Production")));
    }

    [Fact]
    public void In_Development_an_unset_root_falls_back_to_the_temp_folder()
    {
        Should.NotThrow(() => new LocalFileStorage(Options.Create(new FilesOptions()), Environment("Development")));
    }

    private LocalFileStorage StorageAt(string root) =>
        new(Options.Create(new FilesOptions { Local = new LocalStorageOptions { RootPath = root } }), Environment("Production"));

    private TestHostEnvironment Environment(string name) =>
        new() { EnvironmentName = name, ContentRootPath = Path.Combine(_parent, "site") };

    private async Task<List<string>> List(string prefix, DateTimeOffset cutoff)
    {
        var keys = new List<string>();
        await foreach (var key in _storage.ListOlderThanAsync(prefix, cutoff, Ct))
        {
            keys.Add(key);
        }

        return keys;
    }

    private static async Task<byte[]> ReadAll(Stream stream)
    {
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, Ct);
        return buffer.ToArray();
    }

    /// <summary>Delivers one chunk, then cancels the token and waits on it, like a client that drops the connection mid-upload.</summary>
    private sealed class CancellingStream(CancellationTokenSource cancellation) : Stream
    {
        private bool _delivered;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_delivered)
            {
                _delivered = true;
                buffer.Span[..16].Fill(1);
                return 16;
            }

            await cancellation.CancelAsync();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Flush() => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class FailingStream : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("The source broke.");

        public override int Read(byte[] buffer, int offset, int count) => throw new InvalidOperationException("The source broke.");

        public override void Flush() => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class TestHostEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = string.Empty;

        public string ApplicationName { get; set; } = "Test";

        public string ContentRootPath { get; set; } = string.Empty;

        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = null!;
    }
}
