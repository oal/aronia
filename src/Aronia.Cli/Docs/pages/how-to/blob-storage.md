# Store uploads in S3 or Azure Blob Storage

Store uploads in Amazon S3, an S3-compatible store, or Azure Blob Storage, and migrate existing files off local disk.

> **At a glance**
>
> Switch from local disk (`UseFileSystemBlobs`) to object storage whenever you run multiple replicas or ephemeral containers. Keep the bucket or container private because the host serves every file through the Query API and visitors never read from object storage directly.
>
> - For [S3 or S3-compatible stores](/docs/how-to/blob-storage#use-s3-or-an-s3-compatible-store), grant `s3:ListBucket` alongside object permissions; without it, AWS S3 returns `403` instead of `404` on `HEAD` checks for missing keys and breaks uploads ([Grant the permissions it needs](/docs/how-to/blob-storage#4-grant-the-permissions-it-needs)).
> - For [Azure Blob Storage](/docs/how-to/blob-storage#use-azure-blob-storage), set `ServiceUri` (using `DefaultAzureCredential`) or `ConnectionString`, and assign **Storage Blob Data Contributor** on the container.
> - To [move existing files off disk](/docs/how-to/blob-storage#move-existing-files-off-the-filesystem), sync `blobs/` while keeping exact relative paths under any `Prefix`; you can skip `transforms/` (renders regenerate automatically) and `*.tmp` files (incomplete uploads).
> - Run the sync a second time after deploying the new store to catch uploads made during switchover, and keep the old volume until assets load cleanly.

By default, new Aronia projects store uploads on the local disk (`UseFileSystemBlobs`). This works on a single server with a persistent volume. If you run multiple replicas or containers without persistent local storage, use Amazon S3 (or an S3-compatible store such as Cloudflare R2 or MinIO) or Azure Blob Storage instead.

The blob store holds only raw file bytes. Asset metadata, media types, and references live in the database. The host serves published assets through the Query API's asset URLs and unpublished uploads through the authoring `uploads.file` endpoint. Keep the bucket or container private because visitors never read from it directly.

## How blobs are keyed

Blobs are content-addressed using the SHA-256 hash of their bytes, so identical files uploaded twice share the same content hash. Each new put's key combines that hash with a unique ID generated at upload time, and the database row records the full key:

```text
blobs/ab/cd/abcd1234….<id>                 the uploaded file, by its SHA-256
transforms/ab/abcd1234…/<hash>.<id>.webp   a cached image render of that file
```

If you re-upload identical bytes while the file is still present, Aronia reuses the existing key and refreshes `last_uploaded_at`. If the file is missing from the store, the re-upload gets a fresh key and restores the missing bytes. Missing cached image renders regenerate automatically. Setting `Prefix` prepends a path to every key (such as `aronia/blobs/ab/cd/…`) so multiple applications can share one bucket.

## Use S3 or an S3-compatible store

### 1\. Add the package

Add `Aronia.Blobs.S3` at the same version as your other Aronia packages. In template projects, add the version to `Directory.Packages.props`:

```xml
<PackageVersion Include="Aronia.Blobs.S3" Version="$(AroniaVersion)" />
```

Reference the package from the host project:

```xml
<PackageReference Include="Aronia.Blobs.S3" />
```

### 2\. Register the store

In `Program.cs`, replace `UseFileSystemBlobs(...)` with `UseS3Blobs()`:

```csharp
using Aronia.Blobs.S3;

builder.AddAronia(cms => cms
    .UsePostgres(builder.Configuration.GetConnectionString("aronia")
        ?? throw new InvalidOperationException("Set ConnectionStrings:aronia."))
    .AddContentModel<StarterModel>()
    .AddSite<MainSite>()
    .UseS3Blobs()
    .UseNetVips()
    .AddMcp()
    .AddAdmin());
```

`UseS3Blobs()` binds configuration from `Aronia:Blobs:S3`. You can also pass a callback that runs after binding, such as `UseS3Blobs(s3 => s3.Prefix = "cms")`.

### 3\. Configure it

On AWS, only `Bucket` is required. `Region` is optional and falls back to the AWS SDK default. The AWS SDK resolves credentials from its default chain, including environment variables, a shared profile, or the IAM role of your container, task, or instance.

```text
Aronia__Blobs__S3__Bucket=example-cms-uploads
Aronia__Blobs__S3__Region=eu-north-1
```

For an S3-compatible store, also set `ServiceUrl`. If credentials are not in the SDK chain, set both `AccessKey` and `SecretKey`. Setting only one is ignored. Setting `ServiceUrl` turns on path-style URLs (`{endpoint}/{bucket}/{key}`) by default and signs requests for `Region`, which defaults to `us-east-1`.

Cloudflare R2:

```text
Aronia__Blobs__S3__Bucket=example-cms-uploads
Aronia__Blobs__S3__ServiceUrl=https://<account-id>.r2.cloudflarestorage.com
Aronia__Blobs__S3__Region=auto
Aronia__Blobs__S3__AccessKey=<access key id>
Aronia__Blobs__S3__SecretKey=<secret access key>
```

MinIO on the same machine, creating its bucket on first use:

```text
Aronia__Blobs__S3__Bucket=aronia
Aronia__Blobs__S3__ServiceUrl=http://localhost:9000
Aronia__Blobs__S3__AccessKey=minioadmin
Aronia__Blobs__S3__SecretKey=minioadmin
Aronia__Blobs__S3__CreateBucket=true
```

`CreateBucket` and Azure's `CreateContainer` both default to `false`. Enable them only for local stores and tests when you want the host to create a missing bucket or container on first write. `PartSize` (16 MiB default, 5 MiB minimum) and `BlockSize` (8 MiB default, 1 MiB minimum) set the multipart and block upload thresholds. See the [Configuration reference](/docs/ref/configuration#media-and-blob-storage) for every S3 option and default, including `Prefix` and `ForcePathStyle`.

### 4\. Grant the permissions it needs

The host reads, writes, and deletes objects under its prefix. On AWS, attach a policy like this to the host's IAM role or user:

```json
{
  "Version": "2012-10-17",
  "Statement": [
    {
      "Effect": "Allow",
      "Action": [ "s3:GetObject", "s3:PutObject", "s3:DeleteObject", "s3:AbortMultipartUpload" ],
      "Resource": "arn:aws:s3:::example-cms-uploads/*"
    },
    {
      "Effect": "Allow",
      "Action": "s3:ListBucket",
      "Resource": "arn:aws:s3:::example-cms-uploads"
    }
  ]
}
```

> **Warning: Grant s3:ListBucket, not just object permissions**
>
> The host sends `HEAD` requests (`s3:GetObject`) to check whether keys exist before writing, during re-uploads, and when serving files or transforms. On AWS S3, missing `s3:ListBucket` can cause `HEAD` requests for missing keys to return `403 Forbidden` instead of `404 Not Found`. Because Aronia treats only `404` as missing, uploads fail and missing transforms or files return errors instead of re-rendering or returning `404`.

Add `s3:CreateBucket` only if you enable `CreateBucket`.

Do not enable public access, CORS rules, or static website hosting on the bucket. Uploads stream through the host, and the host serves all files.

## Use Azure Blob Storage

### 1\. Add the package and register the store

Add `Aronia.Blobs.Azure` the same way (`<PackageVersion Include="Aronia.Blobs.Azure" Version="$(AroniaVersion)" />` and a `PackageReference`), then replace `UseFileSystemBlobs(...)` in `Program.cs`:

```csharp
using Aronia.Blobs.Azure;

builder.AddAronia(cms => cms
    // …
    .UseAzureBlobs()
    // …
);
```

`UseAzureBlobs()` binds `Aronia:Blobs:Azure` and also accepts a configuration callback that runs after binding.

### 2\. Configure it

To authenticate with managed identity, workload identity, environment credentials, or your local Azure CLI sign-in, set `ServiceUri` to the account's blob endpoint. The store uses `DefaultAzureCredential`:

```text
Aronia__Blobs__Azure__ServiceUri=https://examplecms.blob.core.windows.net
Aronia__Blobs__Azure__Container=uploads
```

Alternatively, provide a storage connection string (such as an account key or Azurite in development):

```text
Aronia__Blobs__Azure__ConnectionString=DefaultEndpointsProtocol=https;AccountName=examplecms;AccountKey=…;EndpointSuffix=core.windows.net
Aronia__Blobs__Azure__Container=uploads
```

One of `ServiceUri` or `ConnectionString` is required.

> **Note: ConnectionString takes precedence over ServiceUri**
>
> If both are set, `ConnectionString` takes precedence.

`ServiceUri` authenticates with `DefaultAzureCredential`. `Container` must be 3 to 63 lowercase letters, digits, and hyphens. The [Configuration reference](/docs/ref/configuration#media-and-blob-storage) lists every Azure option and default, including `Prefix`, `CreateContainer`, and `BlockSize`.

### 3\. Grant the permissions it needs

Assign the **Storage Blob Data Contributor** role on the container (or storage account) to the host's identity so it can read, write, and delete blobs. Create the container in advance and keep `CreateContainer` set to `false` in production so the identity needs permissions only on that container. Leave the container's public access level set to private.

## Move existing files off the filesystem

Aronia has no built-in command to copy blobs between arbitrary stores. If the old host is configured as a [sync source](/docs/topics/sync) and a pull into the new host recorded fall-through blobs, `dotnet aronia sync files` (added in `0.1.0-preview.10`) fetches those files. It only downloads files that still fall through and are still used by an asset, not every file in the old store. Switching stores on the same database, or running on a host that has not pulled first, leaves no fall-through rows to fetch.

You can also copy the files directly because blob keys are identical across stores. The filesystem store places each key at the same relative path under its root (`/data/blobs/blobs/ab/cd/…`), so copy the root directory's contents to the target bucket or container (under `Prefix`, if configured).

The copy must preserve:

- Exact relative paths. `blobs/ab/cd/<sha256>.<id>` under the root must map to `blobs/ab/cd/<sha256>.<id>` in the bucket, or `<prefix>/blobs/…` when using a prefix. Do not rename or flatten directories, because the database stores each exact key.
- Unchanged file bytes. Object metadata such as `Content-Type` does not matter because the host serves files using the media type stored in the database.

You can skip:

- `transforms/`, which holds cached image renders. Copying them avoids re-rendering on first request, though the host regenerates any missing render automatically.
- `*.tmp` files, which are incomplete uploads.

### Steps

1. Copy the files while the old host still runs. For S3 or an S3-compatible store, use the AWS CLI:

   ```sh
   aws s3 sync /data/blobs/blobs s3://example-cms-uploads/blobs --exclude "*.tmp"
   # R2 or MinIO: add --endpoint-url https://<account-id>.r2.cloudflarestorage.com
   ```

   For Azure, use AzCopy:

   ```sh
   azcopy copy "/data/blobs/blobs" "https://examplecms.blob.core.windows.net/uploads" --recursive --exclude-pattern "*.tmp"
   ```

   Each command creates `blobs/` at the top of the bucket or container. Add the prefix to the target path if you use one.
2. Deploy the host with `UseS3Blobs()` or `UseAzureBlobs()` and its configuration.
3. Run the copy command a second time to transfer any files uploaded between the first sync and the switchover.
4. Open several assets (such as images in the admin) to verify they load. Any missing file returns `404` with `"file is missing from the blob store"`.
5. Keep the old volume until you have verified all files.

Two background jobs handle cleanup across all store types. `blobs.collect` deletes unreferenced blobs after `Aronia:Media:BlobGracePeriod` (one day by default, measured from the last upload). `transforms.cleanup` deletes cached renders after `Aronia:Media:TransformCacheRetention` (30 days by default, measured from last use). `transforms.cleanup` keeps pregenerated AVIF renders, and `blobs.collect` removes them along with their blob. See [Media](/docs/topics/media) for details on assets and transforms.

Source: https://getaronia.com/docs/how-to/blob-storage
