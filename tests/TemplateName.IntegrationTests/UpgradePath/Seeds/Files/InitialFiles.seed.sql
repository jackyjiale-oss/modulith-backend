-- Files after InitialFiles: an available image with a thumbnail and its dimensions. Plain T-SQL, no GO.
INSERT INTO [files].[FileObjects] ([Id], [OwnerUserId], [StorageKey], [OriginalFileName], [DeclaredContentType], [DetectedContentType], [Kind], [SizeBytes],
    [ChecksumSha256], [ThumbnailStorageKey], [Width], [Height], [Status], [CreatedAt], [CreatedBy], [UpdatedAt], [UpdatedBy], [IsDeleted], [DeletedAt], [DeletedBy])
VALUES ('f1000000-0000-0000-0000-000000000001', 'f1000000-0000-0000-0000-000000000002', 'ab/upgrade-ladder-blob', N'Upgrade ladder photo.png', 'image/png',
    'image/png', 1, 2048, 'e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855', 'ab/upgrade-ladder-thumbnail', 640, 480, 2,
    '2026-01-02T03:04:05.123', 'f1000000-0000-0000-0000-000000000002', '2026-01-03T03:04:05.123', NULL, 0, NULL, NULL);
