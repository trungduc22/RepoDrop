# RepoDrop

Công cụ **CLI-first** kết hợp giao diện tối giản **NativeShellKit (WinUI 3, MicaAlt)** giúp tạo và phát kho APT cục bộ cho **Cydia (Rootful `iphoneos-arm`)** và **Sileo (Rootful + Rootless `iphoneos-arm64`)** ngay trên Windows qua mạng LAN.

## Thành phần

- **`RepoDrop.Core`**: Đọc `.deb` (`ar` + `control.tar.{gz,bz2,xz,zst}`), sinh `Packages`, `Packages.gz`, `Packages.bz2`, `Packages.zst`, `Release` (`MD5Sum`/`SHA1`/`SHA256`), `depictions/*.json` cho Sileo, `index.html`, và máy chủ HTTP/1.1 (`GET`/`HEAD`/`Range 206`) tự động chặn `404` đối với gói đang tắt.
- **`repodrop` (`RepoDrop.Cli`)**: Công cụ dòng lệnh chính (`init`, `add`, `remove`, `list`, `enable`, `disable`, `inspect`, `config`, `rebuild`, `serve`, `gui`).
- **`RepoDrop.App`**: Vỏ giao diện `NativeShellKit.UI` gọn nhẹ để kéo thả `.deb`, bật/tắt quyền tải từng ứng dụng, bật/tắt máy chủ và quét mã QR.

## Lệnh CLI nhanh

```powershell
repodrop init --origin "Lopitan Local"
repodrop add .\path\to\app.deb
repodrop disable com.example.pkg
repodrop enable com.example.pkg
repodrop list
repodrop serve
```

## Build & Test

```powershell
dotnet build RepoDrop.sln -c Release -p:Platform=x64
dotnet test tests\RepoDrop.Tests\RepoDrop.Tests.csproj -c Release -p:Platform=x64
```
