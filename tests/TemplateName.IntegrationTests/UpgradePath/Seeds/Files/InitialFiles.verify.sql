-- Selects what is wrong after the whole ladder: the file object is gone or lost its owner, its storage keys, its kind, its size, its checksum,
-- its dimensions or its status.
SELECT 'file object lost' WHERE NOT EXISTS (SELECT 1 FROM [files].[FileObjects] WHERE [Id] = 'f1000000-0000-0000-0000-000000000001');

SELECT 'file object changed'
FROM [files].[FileObjects]
WHERE [Id] = 'f1000000-0000-0000-0000-000000000001'
  AND ([OwnerUserId] <> 'f1000000-0000-0000-0000-000000000002' OR [StorageKey] <> 'ab/upgrade-ladder-blob' OR [OriginalFileName] <> N'Upgrade ladder photo.png'
       OR [DeclaredContentType] <> 'image/png' OR [DetectedContentType] <> 'image/png' OR [Kind] <> 1 OR [SizeBytes] <> 2048
       OR [ChecksumSha256] <> 'e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855' OR [ThumbnailStorageKey] <> 'ab/upgrade-ladder-thumbnail'
       OR [Width] <> 640 OR [Height] <> 480 OR [Status] <> 2 OR [IsDeleted] <> 0);
