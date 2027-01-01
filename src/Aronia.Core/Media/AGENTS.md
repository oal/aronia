# Media and files

- Images (M10-A): every upload and render checks `ImageLimits.Check` on the header the processor's `Probe` reads
  (frames, decoded bytes), after `ImageParts.Check` counted the file's segments, chunks or boxes; keep new decoding paths behind both. AVIF encodes take an `AvifBudget` slot (non-blocking for
  requests, which fall back to WebP with `no-store`; blocking for the `transforms.avif` job). Tests: `MediaAvifTests`
  (hold the budget with `AvifBudget.TryEnter()` to force the fallback; run the job with `JobScheduler.RunPendingAsync`).
- Restricted files (M20-C, `Media/RestrictedAssets.cs`): a restricted asset's file is served only with `access`, which
  the engine appends where it makes an asset URL for a reader who sees the asset (`ReadScope.RestrictedAssets`, set by
  `ReadScopes` for any reader who sees more than public content; `ExpandOptions.RestrictedAssets` for stubs, with the
  stub's `ReferencedEntry.Visibility`; `EntryLoader` for authoring reads). A new place that makes an asset URL binds it
  there too. `AssetServer.ServeAsync` checks it before reading anything else (`GetPublishedFileAsync`'s `Restricted`);
  `RestrictedFileTests`, the visibility sweep and `SiteOnlyDatabaseTests` are the checks.
- Files and rows ([10](../../../docs/spec/10-platform.md#removing-files)): a storage key is never used twice (`BlobKeys.NewBlob`, `NewTransform`), and a file is found by its
  row's `storage_key`. Code that removes a row with a file writes the key to `removed_files` in the same transaction, and only `RemovedFiles` calls
  `IBlobStore.DeleteAsync`, outside any transaction. A new way to store a file makes a key of its own.
  A fall-through fetch puts under its row's key with no lock, so code that removes such a row's key records it pending (`AddPendingRemovedFileAsync`). `BlobCollectTests` holds the interleavings.
- A file for a media element goes through `uploads.link` (a signed address on `uploads/{sha256}/content`), never a bearer route: `<video>` and `<audio>` can't send a bearer token.
- Thumbnails of files that aren't images come from `IThumbnailer` and only through `ServeUploadAsync`: never let a public URL start one. `Aronia.Media.Thumbnails` runs its
  programs through `ProgramThumbnailer.RunAsync`, which has the time and output limits and the bare environment. `ThumbnailTests` skip the real `ffmpeg` and `pdftoppm` where they aren't installed.
- Blob stores: `BlobStoreContract` (in `tests/Aronia.IntegrationTests/BlobStoreTests.cs`) is what every `IBlobStore`
  must do; it runs against the file system store, `S3BlobStore` on MinIO and `AzureBlobStore` on Azurite, which
  `BlobEmulators` starts once per run with Testcontainers (MinIO no longer publishes images: the default is
  `docker.io/coollabsio/minio`, a build of its last release; `ARONIA_TEST_MINIO_IMAGE`/`ARONIA_TEST_AZURITE_IMAGE`
  override). A change to the store contract changes the suite. `ContainerRuntime.Configure()` points other test
  containers at Podman.
