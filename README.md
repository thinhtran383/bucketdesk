<div align="center">

<img src="docs/images/logo.png" width="112" alt="Logo BucketDesk">

# BucketDesk

**Quản lý mọi kho S3 của bạn như đang dùng Explorer.**

Ứng dụng Windows mã nguồn mở, giao diện tiếng Việt, cho Amazon S3, Cloudflare R2, Backblaze B2, MinIO, Wasabi<br>và các dịch vụ tương thích S3 khác.

![Windows 10/11](https://img.shields.io/badge/Windows-10%20%7C%2011-0078D4)
![.NET 10](https://img.shields.io/badge/.NET-10-512BD4?logo=dotnet&logoColor=white)
![C#](https://img.shields.io/badge/C%23-WinForms-239120)
[![MIT](https://img.shields.io/badge/license-MIT-green)](LICENSE)
[![GitHub stars](https://img.shields.io/github/stars/thinhtran383/bucketdesk?style=flat&logo=github&color=f5b301)](https://github.com/thinhtran383/bucketdesk/stargazers)

[**⬇️ Tải về**](https://github.com/thinhtran383/bucketdesk/releases/latest) · [**Bắt đầu nhanh**](#-bắt-đầu-nhanh) · [**Tính năng**](#-tính-năng) · [**Dòng lệnh**](#-dòng-lệnh) · [**Hướng dẫn đầy đủ**](docs/HUONG-DAN.md) · [**English**](README.en.md)

<br>

<img src="docs/images/main.png" alt="Cửa sổ chính của BucketDesk: danh sách bucket, nội dung bucket và khung xem trước file" width="900">

</div>

## 💡 Vì sao chọn BucketDesk?

- 🖱️ **Kéo thẳng từ S3 ra Desktop.** Explorer đọc trực tiếp từ bucket, không phải tải vào thư mục tạm trước.
- 🔄 **Đồng bộ giữa hai nhà cung cấp.** Chuyển dữ liệu AWS → R2 hay B2 → MinIO trong một cửa sổ, xem trước kế hoạch rồi mới chạy.
- 🔐 **Mã hoá trước khi rời máy.** AES-256-GCM phía máy bạn, nhà cung cấp chỉ thấy dữ liệu đã mã hoá.
- ⏯️ **Rớt mạng không mất công.** Upload và download lớn tiếp tục được từ chỗ dở, kể cả sau khi tắt ứng dụng.
- 🧹 **Dọn bucket an toàn.** Đưa danh sách key cần giữ, xem trước dung lượng sẽ giảm, rồi mới xoá.

## 🚀 Bắt đầu nhanh

1. Tải file zip từ [bản phát hành mới nhất](https://github.com/thinhtran383/bucketdesk/releases/latest) và giải nén.
2. Chạy `bucketdesk.exe`, không cần cài .NET.
3. Bấm **Tài khoản → Thêm tài khoản**, chọn nhà cung cấp, nhập key, **Kiểm tra kết nối** rồi **Lưu**.

File exe chưa ký số nên Windows SmartScreen có thể cảnh báo ở lần chạy đầu.

### Tự build

Cần Windows 10/11 và [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).

```powershell
git clone https://github.com/thinhtran383/bucketdesk.git
cd bucketdesk
.\build.ps1
.\dist\bucketdesk.exe
```

`dist\bucketdesk.exe` đã kèm runtime, chép sang máy khác chạy được mà không cần cài .NET.
Build bị lỗi? Xem [cách xử lý](docs/HUONG-DAN.md#build-từ-mã-nguồn).

## ✨ Tính năng

| | |
|---|---|
| 📂 **Duyệt file** | Danh sách ảo cho thư mục rất lớn, tìm đệ quy, xem phẳng, xem trước văn bản / ảnh / hex, sửa file văn bản ngay trên bucket |
| 🚚 **Truyền file** | Hàng đợi song song, multipart tới 5 TB, tạm dừng / tiếp tục, giới hạn băng thông, kiểm tra toàn vẹn |
| 🔄 **Đồng bộ** | Thư mục ⇄ bucket và bucket ⇄ bucket, một hoặc hai chiều, mirror, lọc theo mẫu, lưu job |
| 🔐 **Nén và mã hoá** | Gzip và AES-256-GCM phía máy, tự giải khi tải về, khoá dẫn xuất bằng PBKDF2-SHA256 |
| 🕓 **Phiên bản** | Xem, tải, khôi phục phiên bản cũ và file đã xoá |
| 🔗 **Chia sẻ** | URL có chữ ký để tải hoặc upload, tạo cho nhiều file một lần |
| 🛡️ **Quyền và metadata** | ACL, header HTTP, tag, storage class, SSE-S3 / SSE-KMS, sửa hàng loạt |
| ⚙️ **Cài đặt bucket** | Policy, CORS, lifecycle, versioning, static website, logging, mã hoá mặc định |

Chi tiết từng tính năng và phím tắt nằm trong [hướng dẫn đầy đủ](docs/HUONG-DAN.md).

## ☁️ Nhà cung cấp có mẫu sẵn

Amazon S3 · Cloudflare R2 · Backblaze B2 · Wasabi · DigitalOcean Spaces · MinIO · Google Cloud Storage (HMAC) · Akamai / Linode · Scaleway · IDrive e2 · Oracle Cloud

Dịch vụ khác, kể cả nhà cung cấp trong nước: nhập endpoint S3 của họ. Cũng dùng được profile AWS CLI và bucket công khai (ẩn danh).

## 💻 Dòng lệnh

`bd` dùng chung tài khoản đã lưu trong ứng dụng, tiện cho script và Task Scheduler. Chạy trong thư mục chứa `bucketdesk.exe`:

```powershell
# Xem trước việc sao lưu, chưa thay đổi gì
.\bd sync "AWS" D:\du-lieu my-bucket/backup/ --dry-run

# Chép từ AWS sang R2
.\bd sync-buckets "AWS" bucket-a/data/ "R2" bucket-b/data/

# Tạo link tải có hạn 1 giờ
.\bd url "AWS" my-bucket/file.zip --expires 3600
```

[Xem tất cả lệnh →](docs/HUONG-DAN.md#tính-năng)

## 🔒 Bảo mật

- Secret key, session token và mật khẩu proxy được mã hoá bằng **Windows DPAPI**, chỉ user Windows của bạn giải mã được.
- **Quên mật khẩu mã hoá phía máy là mất dữ liệu đã mã hoá.** Hãy lưu nó ở nơi an toàn.

## 🗺️ Chưa hỗ trợ

CloudFront, đăng nhập AWS SSO, sửa Object Lock / legal hold, tự khôi phục hàng đợi khi mở lại ứng dụng.

## 🤝 Đóng góp

Gặp lỗi hoặc có ý tưởng? [Mở issue](https://github.com/thinhtran383/bucketdesk/issues). Pull request luôn được chào đón.

## 📄 Giấy phép

[MIT](LICENSE)

<div align="center">

**Thấy BucketDesk hữu ích? Hãy tặng repo một ⭐ để nhiều người biết đến hơn.**

</div>
