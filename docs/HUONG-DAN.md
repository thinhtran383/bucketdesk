# Hướng dẫn sử dụng BucketDesk

[← Về README](../README.md)

Trình quản lý S3 cá nhân cho Windows 10/11, viết bằng C# (.NET 10, WinForms) và AWS SDK for .NET.
Làm được phần lớn việc của S3 Browser: nhiều tài khoản, duyệt bucket, upload/download có hàng đợi,
multipart có tạm dừng/tiếp tục, đồng bộ thư mục và đồng bộ bucket ⇄ bucket giữa các tài khoản,
nén + mã hoá phía máy trước khi upload, kéo file thẳng ra Explorer, quyền, phiên bản, URL có chữ ký, cài đặt bucket.

## Chạy

1. Tải file zip từ [bản phát hành mới nhất](https://github.com/thinhtran383/bucketdesk/releases/latest) và giải nén vào một thư mục, ví dụ `C:\Tools\BucketDesk`.
2. Chạy `bucketdesk.exe`. Máy chạy không cần cài .NET (bản build mặc định đã kèm runtime).
3. Lần đầu Windows SmartScreen có thể cảnh báo vì exe chưa ký số: bấm **More info → Run anyway**.
4. Bấm **Tài khoản → Thêm tài khoản**, chọn nhà cung cấp, nhập access key / secret key, bấm **Kiểm tra kết nối**, rồi **Lưu**.

Exe đã tắt CET (lỗi 0x80131506 trên một số máy Windows 10 khi chạy .NET 10).

## Giao diện

Mỗi vùng (danh sách bucket, nội dung, các thẻ bên dưới) có khung viền và dòng tiêu đề riêng; bảng có kẻ dòng và tô xen kẽ màu nền;
nút và menu dùng icon nét đơn sắc tự vẽ, rõ ở mọi mức phóng to màn hình (100% đến 200%).

## Tài khoản

| Loại | Dùng khi |
|---|---|
| Amazon S3 (access key) | AWS thường. Để trống endpoint, chọn region mặc định. Ứng dụng tự tìm đúng region cho từng bucket. |
| Dịch vụ tương thích S3 | Cloudflare R2, Backblaze B2, Wasabi, DigitalOcean Spaces, MinIO, Google Cloud Storage (HMAC), Linode, Scaleway, Oracle, IDrive e2, hoặc nhà cung cấp trong nước. Chọn mẫu rồi sửa endpoint. |
| Profile AWS CLI | Dùng profile trong `%USERPROFILE%\.aws\credentials` / `config` (kể cả assume role). **Tài khoản → Nhập profile từ AWS CLI** thêm tất cả một lần. |
| Ẩn danh | Bucket công khai. Thêm tên bucket ở ô "Bucket ngoài". |

Mỗi tài khoản có tuỳ chọn riêng: path-style, Transfer Acceleration, dual-stack, proxy (host/port/user/mật khẩu),
bỏ qua lỗi chứng chỉ TLS (chỉ cho máy chủ nội bộ), storage class tuỳ chỉnh, danh sách bucket được chia sẻ.

**Bảo mật:** secret key, session token và mật khẩu proxy được mã hoá bằng Windows DPAPI (theo tài khoản Windows của bạn)
trước khi ghi vào `%APPDATA%\BucketDesk\accounts.json`. File này chép sang máy khác hoặc user khác sẽ không giải mã được,
bạn chỉ cần nhập lại secret.

## Tính năng

**Duyệt và quản lý file**
- Danh sách bucket có ô lọc; tạo / xoá bucket (bucket còn dữ liệu phải gõ lại tên để xác nhận), thêm bucket ngoài.
- Duyệt thư mục, thanh đường dẫn gõ được (`bucket/prefix` hoặc `s3://...`), quay lại, lên cấp, sắp xếp theo cột, icon theo loại file.
- Danh sách ảo: thư mục hàng triệu object vẫn mượt, tải dần từng trang.
- Lọc nhanh trong danh sách, **tìm đệ quy** theo tên (`*`, `?`), **xem phẳng** mọi file trong thư mục con.
- Tạo thư mục, tạo / sửa file văn bản ngay trên bucket, đổi tên file và thư mục, xoá (cả thư mục).
- Copy / Cut / Paste giữa thư mục, bucket và **giữa các tài khoản khác nhau** (copy phía server khi cùng tài khoản, kể cả file > 5 GB).
- Kéo thả file/thư mục từ Explorer vào để upload, kéo thả trong danh sách vào thư mục để di chuyển (giữ Ctrl để copy), dán file từ Explorer bằng Ctrl+V.
- **Kéo file / thư mục từ BucketDesk thả ra Explorer hoặc Desktop** để tải về: Windows đọc thẳng từ S3 và hiện hộp tiến độ copy của Explorer,
  không cần tải trước vào thư mục tạm. File nén / mã hoá phía máy được giải trên đường đi. Đừng đóng BucketDesk khi Explorer đang copy.
  Thư mục quá 20.000 file thì dùng "Tải về".
- Thống kê dung lượng bucket / thư mục.
- Xem trước văn bản, ảnh, hex. Thẻ **Thông tin** hiện ETag, storage class, mã hoá, version, Object Lock, URL.

**Truyền file**
- Hàng đợi chạy song song (chỉnh số luồng), tiến độ, tốc độ, tạm dừng / tiếp tục / huỷ / thử lại, tự thử lại khi lỗi mạng.
- Multipart cho file lớn (tới 5 TB, tự tăng part size), nhiều part song song mỗi file.
- **Tiếp tục** upload và download bị ngắt, kể cả sau khi tắt ứng dụng: upload/tải lại đúng file đó vào đúng chỗ, ứng dụng nối tiếp phần còn thiếu.
- Kiểm tra toàn vẹn: gửi Content-MD5 khi upload, so MD5 / ETag multipart sau khi download.
- Giữ ngày sửa đổi file (metadata `bd-mtime`).
- Giới hạn băng thông chung (KB/s), chỉnh ngay khi đang chạy.

**Nén và mã hoá phía máy** (giống tính năng Pro của S3 Browser)
- Nén gzip và/hoặc mã hoá AES-256-GCM trên máy bạn **trước khi** gửi lên S3: nhà cung cấp chỉ thấy dữ liệu đã mã hoá.
- Bật theo từng lần upload (menu **Upload có nén / mã hoá**), theo quy tắc mẫu tên file (Công cụ → Quy tắc upload tự động), hoặc trong job đồng bộ.
- Mật khẩu đặt ở **Công cụ → Mật khẩu mã hoá phía máy**, lưu trên máy bằng DPAPI. Khoá dẫn xuất bằng PBKDF2-SHA256 (200.000 vòng, salt riêng mỗi file);
  mỗi khối 1 MiB có tag xác thực, sửa hay cắt file đều bị phát hiện. Đổi mật khẩu thì giữ mật khẩu cũ trong danh sách để mở file cũ.
- Tải về (kể cả kéo ra Explorer, mở file, xem trước, đồng bộ) tự giải nén / giải mã và kiểm MD5 của file gốc. Mức nén chỉnh ở Cài đặt.
- File chỉ nén được lưu dạng gzip chuẩn với `Content-Encoding: gzip`, nên mở bằng URL trên trình duyệt vẫn ra nội dung gốc.
- **Quên mật khẩu là mất dữ liệu đã mã hoá.** Hãy ghi mật khẩu ở nơi an toàn.

**Giữ lại theo danh sách key** (Công cụ → Giữ lại theo danh sách key, hoặc chuột phải bucket / thư mục)
- Nạp file .txt / .csv (mỗi dòng một key) hoặc dán danh sách. Key có thể là key đầy đủ, key tính từ prefix đang xét,
  `s3://bucket/key`, URL, hoặc cột đầu của CSV (dòng tiêu đề `key` được bỏ qua).
- Bấm **So sánh với bucket**: ứng dụng quét toàn bộ bucket / prefix (có hiện tiến độ, dừng được), rồi cho biết
  bao nhiêu object được giữ, bao nhiêu object không có trong danh sách, và **dung lượng sẽ giảm** khi xoá chúng.
  Thẻ "Không thấy trên bucket" liệt kê key có trong danh sách nhưng không tồn tại.
- **Xuất danh sách xoá (CSV)** để lưu lại trước. Chỉ khi bấm **Xoá** và xác nhận (trên 1.000 object phải gõ lại đúng số lượng)
  thì việc xoá mới được đưa vào hàng đợi.
- Bucket bật versioning: để bật ô "Xoá luôn mọi phiên bản cũ" thì dung lượng mới giảm thật; tắt thì S3 chỉ đặt dấu xoá (vẫn khôi phục được).
- Marker thư mục rỗng không bị xoá.

**Đồng bộ** (Công cụ → Đồng bộ)
- Thư mục máy ⇄ bucket: máy → S3, S3 → máy, hoặc hai chiều (bản mới hơn thắng). Có thể nén / mã hoá khi upload.
- **Bucket ⇄ bucket**, kể cả giữa hai tài khoản hoặc hai nhà cung cấp khác nhau (ví dụ AWS → R2): nguồn → đích, đích → nguồn, hoặc hai chiều.
  Cùng tài khoản thì copy phía server, khác tài khoản thì truyền dữ liệu qua máy bạn.
- So sánh theo kích thước + thời gian, chỉ kích thước, hoặc checksum MD5 / ETag.
- Chế độ mirror xoá file thừa ở đích (có hỏi lại), mẫu "chỉ gồm" / "loại trừ", bỏ qua thư mục rỗng.
- Xem trước kế hoạch trước khi chạy, lưu nhiều job, mỗi job chọn tài khoản riêng.

**Quyền, header, tag, phiên bản**
- Sửa ACL file và bucket dạng bảng ô đánh dấu; nút Công khai đọc / Riêng tư; áp cho nhiều file và cả thư mục.
- Sửa header HTTP (Content-Type, Cache-Control, Content-Disposition, …) và metadata `x-amz-meta-*`, cho một hay nhiều file.
- Quy tắc upload tự động theo mẫu tên file: header, metadata, storage class, mã hoá, ACL, tag, có biến `{filename} {ext} {date} {datetime} {size} {key}`.
- Tag object và tag bucket.
- Đổi storage class hàng loạt (STANDARD, IA, One Zone-IA, Intelligent-Tiering, Glacier IR, Glacier, Deep Archive, và class tuỳ chỉnh).
- Mã hoá phía server SSE-S3 / SSE-KMS hàng loạt.
- Khôi phục từ Glacier / Deep Archive (Standard / Bulk / Expedited).
- Danh sách phiên bản: tải, xem trước, tạo URL, đưa phiên bản cũ thành hiện tại, xoá vĩnh viễn. **Hiện file đã xoá** và khôi phục chúng.

**URL**
- URL có chữ ký để tải (có thể buộc tải về với tên file) hoặc để upload (PUT), chọn thời hạn; URL công khai không ký; S3 URI. Tạo cho nhiều file một lần.

**Cài đặt bucket** (chuột phải bucket → Cài đặt bucket)
- Versioning, Requester Pays, Transfer Acceleration, Block Public Access, xem Object Lock.
- Bucket policy (kèm mẫu: công khai đọc, chỉ HTTPS, chia sẻ cho tài khoản AWS khác).
- CORS và Lifecycle dạng JSON giống AWS CLI (kèm mẫu, kiểm tra JSON).
- Static website hosting (trang chỉ mục, trang lỗi, chuyển hướng), server access logging (tự cấp quyền cho bucket nhận log).
- Mã hoá mặc định (AES256 / KMS / DSSE-KMS, Bucket Key), tag cost allocation, ACL bucket.
- Danh sách upload multipart dở dang và huỷ chúng.

**Dòng lệnh** (dùng chung tài khoản đã lưu)

```
bd accounts
bd ls   "Tên tài khoản" [bucket[/prefix]] [--recursive]
bd get  "Tên tài khoản" bucket/prefix/ D:\tai-ve [--include "*.jpg"] [--exclude "*.tmp"] [--dry-run]
bd put  "Tên tài khoản" D:\anh bucket/anh/ [--include ...] [--compress] [--encrypt] [--dry-run]
bd sync "Tên tài khoản" D:\du-lieu bucket/backup/ [--direction up|down|both] [--delete] [--compare time|size|md5] [--compress] [--encrypt] [--dry-run]
bd sync-buckets "TK nguồn" bucket-a/data/ "TK đích" bucket-b/backup/ [--direction up|down|both] [--delete] [--compare ...] [--dry-run]
bd keep "Tên tài khoản" bucket/prefix/ D:\giu-lai.txt [--export se-xoa.csv] [--delete] [--all-versions]
bd url  "Tên tài khoản" bucket/file.zip [--expires 3600] [--unsigned]
bd rm   "Tên tài khoản" bucket/prefix/ --recursive
bd mb   "Tên tài khoản" ten-bucket [--region ap-southeast-1]
bd rb   "Tên tài khoản" ten-bucket [--force]
```

`bd.cmd` nằm cạnh exe và chạy `bucketdesk.exe` đợi kết quả trong cùng cửa sổ. Có thể gọi thẳng `bucketdesk.exe ls ...`,
nhưng vì là ứng dụng cửa sổ nên dấu nhắc lệnh hiện lại trước khi kết quả in xong.

## Phím tắt

| Phím | Việc |
|---|---|
| Enter / nháy đúp | Mở thư mục hoặc mở file (tải về thư mục tạm rồi mở) |
| Backspace | Lên thư mục cha (hoặc thoát kết quả tìm) |
| Alt+← | Quay lại |
| F5 | Làm mới |
| F2 | Đổi tên |
| Delete | Xoá |
| Ctrl+C / Ctrl+X / Ctrl+V | Copy / cắt / dán (dán file từ Explorer = upload) |
| Ctrl+A | Chọn tất cả |
| Ctrl+U / Ctrl+D | Upload / tải về |
| Ctrl+N | Thư mục mới |
| Ctrl+F | Tìm |
| Ctrl+L | Sửa đường dẫn |

## Dữ liệu của ứng dụng

`%APPDATA%\BucketDesk\`: `accounts.json` (tài khoản, bí mật đã mã hoá), `keys.json` (mật khẩu mã hoá phía máy, đã mã hoá DPAPI),
`settings.json` (cài đặt, quy tắc upload, job đồng bộ),
`resume\` (trạng thái để tiếp tục upload/download), `logs\` (nhật ký theo ngày). Xoá thư mục này là đưa ứng dụng về trạng thái mới.

## Lỗi hay gặp

- **SignatureDoesNotMatch / RequestTimeTooSkewed:** đồng hồ máy lệch; bật đồng bộ giờ của Windows.
- **Dịch vụ tương thích báo lỗi checksum hoặc header lạ:** để bật ô "Chỉ tính checksum khi bắt buộc" trong tài khoản (mặc định đã bật).
- **R2 / B2 / MinIO không thấy bucket:** kiểm tra endpoint và ô path-style.
- **ACL báo AccessControlListNotSupported:** bucket đang tắt ACL (mặc định với bucket AWS mới); dùng bucket policy.

## Build từ mã nguồn

Cần .NET 10 SDK (`winget install Microsoft.DotNet.SDK.10`), rồi trong PowerShell ở thư mục gốc của repo:

```powershell
.\build.ps1                       # ra dist\bucketdesk.exe tự chứa (~50 MB)
.\build.ps1 -FrameworkDependent   # exe nhỏ, cần cài .NET 10 Desktop Runtime
.\build.ps1 -RunTests             # chạy 38 test, cần moto_server (pip install "moto[server]")
```

Lỗi khi build:
- **NU1100 / không tìm thấy package:** máy chưa có nguồn NuGet, chạy `dotnet nuget add source https://api.nuget.org/v3/index.json -n nuget.org`.
- **"Your Windows doesn't fully support CET":** trình biên dịch của SDK không chạy được trên bản Windows đang dùng; cài đủ bản cập nhật Windows rồi build lại.

Cấu trúc:
- `src/BucketDesk.Core`: phần lõi không phụ thuộc giao diện (S3, hàng đợi, multipart, đồng bộ, cấu hình bucket, dòng lệnh).
- `src/BucketDesk`: giao diện WinForms, DPAPI, chế độ dòng lệnh.
- `tests/BucketDesk.Tests`: test đơn vị và test tích hợp với S3 giả lập (moto).

## Chưa có so với S3 Browser

CloudFront (phân phối, invalidation), trình hướng dẫn chia sẻ bằng IAM, đăng nhập AWS SSO,
sửa Object Lock / legal hold (hiện chỉ xem), hàng đợi tự khôi phục sau khi mở lại ứng dụng
(file dở dang vẫn tiếp tục được khi bạn chạy lại đúng lệnh upload/tải).
