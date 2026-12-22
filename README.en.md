<div align="center">

<img src="docs/images/logo.png" width="112" alt="BucketDesk logo">

# BucketDesk

**Manage all your S3 storage as if it were Windows Explorer.**

An open-source Windows app for Amazon S3, Cloudflare R2, Backblaze B2, MinIO, Wasabi and other S3-compatible services.

[Tiếng Việt](README.md)

<img src="docs/images/main.png" alt="BucketDesk main window with bucket list, bucket contents and file preview" width="900">

</div>

> The app interface and the full guide are currently in Vietnamese.

## Highlights

- 🖱️ **Drag files straight from S3 to your desktop**, with no temporary download first.
- 🔄 **Sync across providers and accounts**, such as AWS → R2, with a preview before anything runs.
- 🔐 **Client-side AES-256-GCM encryption** and gzip compression before upload.
- ⏯️ **Resumable multipart transfers**, even after closing the app.
- 🧹 **Clean up by keep-list**: see how much space you would free before deleting.
- 🛡️ **Versions, ACLs, tags, headers, presigned URLs**, and bucket policy, CORS and lifecycle settings.
- ⌨️ **Command line** (`bd`) that shares the accounts saved in the app.

## Quick start

Download the zip from the [latest release](https://github.com/thinhtran383/bucketdesk/releases/latest), extract it and run `bucketdesk.exe`. No .NET install needed. The exe is not code-signed, so SmartScreen may show a warning.

To build from source you need Windows 10/11 and the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).

```powershell
git clone https://github.com/thinhtran383/bucketdesk.git
cd bucketdesk
.\build.ps1
.\dist\bucketdesk.exe
```

Saved credentials are encrypted with Windows DPAPI for your Windows user.

Released under the [MIT License](LICENSE).

If BucketDesk is useful to you, please consider giving it a ⭐.
