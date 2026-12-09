using CasCap.Abstractions;
using CasCap.Exceptions;

namespace CasCap.Tests.Unit;

/// <summary>
/// Tests backup outcomes produced by <see cref="BackupService"/> against an in-memory destination.
/// </summary>
[Trait("Category", "Backup")]
public sealed class BackupServiceTests
{
    private const string PhotoSha256 = "55c64d0fcd6f9d5f7c828093857e3fdfda68478bb4e9bd24d481ef391c7804e8";

    [Fact]
    public async Task BackUpAsync()
    {
        using var folder = new TemporaryMediaFolder();
        folder.AddFile("Camera/IMG_0001.jpg", "photo");
        folder.AddFile("Camera/VID_0001.mp4", "video");
        var destination = new InMemoryBackupDestination();
        var reports = new List<BackupProgress>();

        using var service = CreateService(folder, destination);
        var summary = await service.BackUpAsync(new SynchronousProgress<BackupProgress>(reports.Add), TestContext.Current.CancellationToken);

        Assert.Equal((2, 2, 10L), (summary.ItemCount, summary.UploadedCount, summary.UploadedBytes));
        Assert.Equal("photo"u8.ToArray(), destination.Backups["Camera/IMG_0001.jpg"].Content);
        Assert.Equal(new BackupProgress(2, 2, 10), reports[^1]);
    }

    [Fact]
    public async Task BackUpAsync_ExistingBackups()
    {
        using var folder = new TemporaryMediaFolder();
        folder.AddFile("same.jpg", "photo");
        folder.AddFile("changed.jpg", "photo");
        folder.AddFile("unverified.jpg", "photo");
        var destination = new InMemoryBackupDestination();
        using var service = CreateService(folder, destination);
        _ = await service.BackUpAsync(null, TestContext.Current.CancellationToken);
        destination.Backups["changed.jpg"] = new("0000", []);
        destination.Backups["unverified.jpg"] = new(null, []);

        var summary = await service.BackUpAsync(null, TestContext.Current.CancellationToken);

        Assert.Equal(
            (0, 1, 1, 1),
            (summary.UploadedCount, summary.AlreadyBackedUpCount, summary.ConflictCount, summary.UnverifiedCount));
        Assert.Equal(("0000", 0), (destination.Backups["changed.jpg"].Sha256, destination.Backups["changed.jpg"].Content.Length));
    }

    [Theory]
    [InlineData(true, 1, 0)]
    [InlineData(false, 0, 1)]
    public async Task BackUpAsync_ConcurrentWriter(bool sameContent, int alreadyBackedUp, int conflicts)
    {
        using var folder = new TemporaryMediaFolder();
        folder.AddFile("IMG_0001.jpg", "photo");
        var destination = new InMemoryBackupDestination
        {
            ConcurrentWrite = ("IMG_0001.jpg", sameContent ? PhotoSha256 : "0000"),
        };

        using var service = CreateService(folder, destination);
        var summary = await service.BackUpAsync(null, TestContext.Current.CancellationToken);

        Assert.Equal((0, alreadyBackedUp, conflicts), (summary.UploadedCount, summary.AlreadyBackedUpCount, summary.ConflictCount));
    }

    [Fact]
    public async Task BackUpAsync_UnreadableItem()
    {
        using var folder = new TemporaryMediaFolder();
        folder.AddFile("IMG_0001.jpg", "photo");
        var lockedPath = folder.AddFile("IMG_0002.jpg", "locked");

        using var service = CreateService(folder, new InMemoryBackupDestination());
        BackupSummary summary;
        using (new FileStream(lockedPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            summary = await service.BackUpAsync(null, TestContext.Current.CancellationToken);

        Assert.Equal((2, 1, 1), (summary.ItemCount, summary.UploadedCount, summary.UnreadableCount));
    }

    [Fact]
    public async Task BackUpAsync_ItemChangedAfterHashing()
    {
        var source = new ChangingMediaSource("IMG_0001.jpg", "photo"u8.ToArray(), "edited photo"u8.ToArray());
        var destination = new InMemoryBackupDestination();
        using var service = new BackupService(NullLogger<BackupService>.Instance, TimeProvider.System, source, destination);

        var summary = await service.BackUpAsync(null, TestContext.Current.CancellationToken);

        Assert.Equal((1, 0, 1, 0L), (summary.ItemCount, summary.UploadedCount, summary.ChangedCount, summary.UploadedBytes));
        Assert.Empty(destination.Backups);
    }

    [Fact]
    public async Task BackUpAsync_DestinationFailure()
    {
        using var folder = new TemporaryMediaFolder();
        folder.AddFile("IMG_0001.jpg", "photo");
        var failure = new BackupDestinationException("Destination unavailable.", new InvalidOperationException());
        var destination = new InMemoryBackupDestination { Failure = failure };

        using var service = CreateService(folder, destination);
        var exception = await Assert.ThrowsAsync<BackupDestinationException>(
            () => service.BackUpAsync(null, TestContext.Current.CancellationToken));

        Assert.Same(failure, exception);
    }

    [Fact]
    public async Task BackUpAsync_SerializesRuns()
    {
        var source = new GatedMediaSource();
        using var service = new BackupService(
            NullLogger<BackupService>.Instance, TimeProvider.System, source, new InMemoryBackupDestination());

        var first = service.BackUpAsync(null, TestContext.Current.CancellationToken);
        var second = service.BackUpAsync(null, TestContext.Current.CancellationToken);
        var startedWhileFirstRuns = source.DiscoverCount;
        source.Open();
        _ = await Task.WhenAll(first, second);

        Assert.Equal((1, 2), (startedWhileFirstRuns, source.DiscoverCount));
    }

    [Fact]
    public async Task BackUpAsync_CancelsEnumeration()
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var source = new EnumerationCancellationMediaSource(cancellation.Cancel);
        using var service = new BackupService(
            NullLogger<BackupService>.Instance, TimeProvider.System, source, new InMemoryBackupDestination());

        // S9426: the discovery argument does not guarantee propagation to GetAsyncEnumerator.
        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => service.BackUpAsync(null, cancellation.Token));

        Assert.Equal(cancellation.Token, source.EnumerationToken);
        Assert.Equal(cancellation.Token, exception.CancellationToken);
    }

    [Fact]
    public async Task BackUpChangesAsync_WithoutCheckpoint()
    {
        var source = new ChangeTrackingMediaSource();
        source.Add("IMG_0001.jpg", "photo");
        source.Add("IMG_0002.jpg", "second photo");
        var checkpoint = new InMemoryCheckpointStore();
        using var service = CreateService(source, checkpoint);

        var summary = await service.BackUpChangesAsync(null, TestContext.Current.CancellationToken);

        Assert.Equal((2, 2, "2"), (summary.ItemCount, summary.UploadedCount, checkpoint.ChangeToken));
    }

    [Fact]
    public async Task BackUpChangesAsync_FromCheckpoint()
    {
        var source = new ChangeTrackingMediaSource();
        source.Add("IMG_0001.jpg", "photo");
        var checkpoint = new InMemoryCheckpointStore();
        var destination = new InMemoryBackupDestination();
        using var service = CreateService(source, checkpoint, destination);
        _ = await service.BackUpAsync(null, TestContext.Current.CancellationToken);
        source.Add("IMG_0002.jpg", "second photo");

        var summary = await service.BackUpChangesAsync(null, TestContext.Current.CancellationToken);

        Assert.Equal((1, 1, "2"), (summary.ItemCount, summary.UploadedCount, checkpoint.ChangeToken));
        Assert.Equal(2, destination.Backups.Count);
    }

    [Fact]
    public async Task BackUpChangesAsync_UnreadableItemKeepsCheckpoint()
    {
        var source = new ChangeTrackingMediaSource();
        source.Add("IMG_0001.jpg", "photo");
        var checkpoint = new InMemoryCheckpointStore();
        using var service = CreateService(source, checkpoint);
        _ = await service.BackUpAsync(null, TestContext.Current.CancellationToken);
        source.Add("IMG_0002.jpg", "locked", unreadable: true);

        var summary = await service.BackUpChangesAsync(null, TestContext.Current.CancellationToken);

        Assert.Equal((1, 1, "1"), (summary.ItemCount, summary.UnreadableCount, checkpoint.ChangeToken));
    }

    private static BackupService CreateService(
        ChangeTrackingMediaSource source,
        InMemoryCheckpointStore checkpoint,
        InMemoryBackupDestination? destination = null) =>
        new(NullLogger<BackupService>.Instance, TimeProvider.System, source, destination ?? new InMemoryBackupDestination(), checkpoint);

    [Theory]
    [InlineData(BackupCheckMode.Quick, 2)]
    [InlineData(BackupCheckMode.Full, 3)]
    public async Task BackUpAsync_CheckMode(BackupCheckMode mode, int expectedOpens)
    {
        var source = new ChangeTrackingMediaSource();
        source.Add("IMG_0001.jpg", "photo");
        var config = new StaticOptionsMonitor<BackupConfig>(new BackupConfig { CheckMode = mode });
        using var service = new BackupService(
            NullLogger<BackupService>.Instance, TimeProvider.System, source, new InMemoryBackupDestination(), config: config);
        _ = await service.BackUpAsync(null, TestContext.Current.CancellationToken);

        var summary = await service.BackUpAsync(null, TestContext.Current.CancellationToken);

        Assert.Equal((1, expectedOpens), (summary.AlreadyBackedUpCount, source.OpenCount));
    }

    [Fact]
    public async Task BackUpAsync_QuickCheckHashesWithoutRecordedSource()
    {
        var source = new ChangeTrackingMediaSource();
        source.Add("IMG_0001.jpg", "photo");
        var destination = new InMemoryBackupDestination();
        destination.Backups["IMG_0001.jpg"] = new(PhotoSha256, []);
        using var service = new BackupService(NullLogger<BackupService>.Instance, TimeProvider.System, source, destination);

        var summary = await service.BackUpAsync(null, TestContext.Current.CancellationToken);

        Assert.Equal((1, 1), (summary.AlreadyBackedUpCount, source.OpenCount));
    }

    [Fact]
    public async Task BackUpAsync_ReportsItemPhases()
    {
        var source = new ChangeTrackingMediaSource();
        source.Add("IMG_0001.jpg", "photo");
        var reports = new List<BackupProgress>();
        using var service = new BackupService(
            NullLogger<BackupService>.Instance, TimeProvider.System, source, new InMemoryBackupDestination());

        _ = await service.BackUpAsync(new SynchronousProgress<BackupProgress>(reports.Add), TestContext.Current.CancellationToken);

        Assert.Equal(
            [BackupItemPhase.Checking, BackupItemPhase.Hashing, BackupItemPhase.Uploading],
            reports.Select(report => report.Phase).Where(phase => phase != BackupItemPhase.None).Distinct());
        Assert.Contains(reports, report => report is { Phase: BackupItemPhase.Uploading, CurrentItemBytes: 5, CurrentItemName: "IMG_0001.jpg" });
    }

    [Fact]
    public async Task BackUpAsync_RecordsLog()
    {
        var source = new ChangeTrackingMediaSource();
        source.Add("IMG_0001.jpg", "photo");
        var log = new InMemoryBackupLog();
        using var service = new BackupService(
            NullLogger<BackupService>.Instance, TimeProvider.System, source, new InMemoryBackupDestination(), backupLog: log);

        _ = await service.BackUpAsync(null, TestContext.Current.CancellationToken);

        var entries = log.GetEntries();
        Assert.Equal(3, entries.Count);
        Assert.StartsWith("Backup finished: 1 checked, 1 uploaded", entries[0].Message, StringComparison.Ordinal);
        Assert.Equal(("Uploaded.", "IMG_0001.jpg", 5L), (entries[1].Message, entries[1].FileName, entries[1].SizeBytes));
        Assert.StartsWith("Backup started", entries[2].Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BackUpAsync_RecordsLogOnDestinationFailure()
    {
        var source = new ChangeTrackingMediaSource();
        source.Add("IMG_0001.jpg", "photo");
        var log = new InMemoryBackupLog();
        var destination = new InMemoryBackupDestination
        {
            Failure = new Exceptions.BackupDestinationException("Destination unavailable.", new InvalidOperationException()),
        };
        using var service = new BackupService(
            NullLogger<BackupService>.Instance, TimeProvider.System, source, destination, backupLog: log);

        _ = await Assert.ThrowsAsync<Exceptions.BackupDestinationException>(
            () => service.BackUpAsync(null, TestContext.Current.CancellationToken));

        Assert.Equal((BackupLogLevel.Error, "Backup stopped: Destination unavailable."), (log.GetEntries()[0].Level, log.GetEntries()[0].Message));
    }

    private static BackupService CreateService(TemporaryMediaFolder folder, InMemoryBackupDestination destination) =>
        new(NullLogger<BackupService>.Instance, TimeProvider.System, folder.Source, destination);

    /// <summary>Observes cancellation supplied to enumeration independently of the discovery argument.</summary>
    /// <param name="onEnumerationStarted">Cancels the caller after enumeration starts.</param>
    private sealed class EnumerationCancellationMediaSource(Action onEnumerationStarted) : IMediaSource
    {
        /// <summary>Gets the token supplied to the enumerator.</summary>
        public CancellationToken EnumerationToken { get; private set; }

        /// <inheritdoc/>
        public IAsyncEnumerable<MediaItem> DiscoverAsync(CancellationToken cancellationToken) => EnumerateAsync(CancellationToken.None);

        /// <inheritdoc/>
        public Task<Stream> OpenReadAsync(MediaItem item, CancellationToken cancellationToken) =>
            throw new NotSupportedException("The cancellation source discovers no items.");

        private async IAsyncEnumerable<MediaItem> EnumerateAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            EnumerationToken = cancellationToken;
            onEnumerationStarted();
            cancellationToken.ThrowIfCancellationRequested();
            yield break;
        }
    }
}
