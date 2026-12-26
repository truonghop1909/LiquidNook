# ✨ Liquid Nook — Liquid Glass Desktop Suite for Windows 10/11

**Liquid Nook** là bộ tiện ích màn hình nền phong cách **Liquid Glass** siêu nhẹ (~400 KB, zero external NuGet dependencies) dành cho Windows 10/11, kết hợp giữa thẩm mỹ kính mờ trong suốt, viền đèn **GPU Neon Border (Direct3D 11 + HLSL + DirectComposition)**, **Click Ripple kính mờ**, **Bể cá Aquarium** và đầy đủ widget làm việc hằng ngày.

---

## 🌟 Tính năng nổi bật (v4.4.0)

### 🌈 Viền màn hình GPU Neon Border (`modules/neon`)
- **Direct3D 11 + HLSL Pixel Shader + DirectComposition:** chạy trực tiếp trên GPU, không cần thư viện ngoài, tự động fallback WARP nếu không có GPU rời.
- **Hình học 4 góc chuẩn:** góc ngoài lấp khít vuông `0px` sát mép màn hình, đường bo góc trong & quầng sáng đồng tâm bo cong mượt theo cùng thanh trượt **`Bo góc trong`** (`0–24px`), độ dày lõi co giãn đồng bộ 1:1 (`2.0–6.0px`).
- **Bộ màu Luxury Dual-Tone:** đồng bộ trực tiếp ngôn ngữ ánh sáng với vòng **CPU / RAM** của System Monitor (`Ocean Blue`, `Cyber Violet`, `Red Moon`, `Emerald Night`, `Champagne Gold`, `Glacier White` + mã Hex tự do).
- **3 chế độ hoạt động:**
  - `Viền tĩnh dịu`: render **1 lần duy nhất** lên GPU swapchain rồi dừng timer (`~0% CPU/GPU`).
  - `RGB chuyển màu chậm`: chuyển sắc mượt giới hạn `30 FPS`.
  - `LED theo nhạc`: bắt âm thanh hệ thống qua **WASAPI Loopback** (không dùng mic) ở `50 FPS`, tự nghỉ khi im lặng.
- **UIAccess (`ZBID_UIACCESS`):** khi cài qua `Install-LiquidNook.bat`, viền LED luôn nổi ngoài cùng trên cả **Taskbar & Start Menu**, `click-through` tuyệt đối, chuẩn **Per-Monitor V2 DPI** (1–2+ màn hình), và tự giải phóng toàn bộ tài nguyên GPU khi tắt hoặc mở ứng dụng toàn màn hình.
- **Taskbar Music LED Visualizer:** thanh 20 cột LED nhảy theo nhạc độc lập trên Taskbar màn trái.

### 💧 Gợn sóng kính mờ khi click — Click Ripple (`modules/ripple`)
- **Thuần theo sự kiện (`WH_MOUSE_LL`):** không có vòng lặp chạy nền (`~0% CPU` khi không chạm chuột).
- Dùng **pool 4 cửa sổ mini (`120×120px`)** `click-through`, tỏa vòng tròn kính mờ mảnh `1.5px` theo đường cong `ease-out cubic` rồi tan hoàn toàn trong **`0.4s`**.
- Tùy chỉnh ngay trong Hub: **3 chế độ màu** (`Trắng kính`, `Đồng bộ màu Viền Neon`, `Màu tự do Hex`), thanh trượt **Kích thước sóng (`24–64px`)**, **Độ mờ (`Opacity`)** và bật/tắt **Chuột phải**.

### 🖥️ Bộ Widget Liquid Glass & Quản lý Desktop
- **Liquid Dock & App Drawer:** tự động **gom toàn bộ app, shortcut, file, thư mục và biểu tượng hệ thống trên Desktop vào Dock** (tự tạo shortcut `.lnk` cho mục chưa có shortcut, không xóa file gốc) và **ẩn gọn biểu tượng Desktop** khi cài đặt (có công tắc bật/tắt trong Hub và tự khôi phục khi gỡ app).
- **Writing Nook:** ghi chú kính mờ siêu nhẹ, hỗ trợ checklist, lưu bất đồng bộ an toàn kèm sao lưu `.bak`.
- **System Monitor 3D:** vòng CPU/RAM Liquid Glass phát sáng, nhiệt độ CPU, Uptime và đồ thị **LIVE LOAD** responsive không vỡ chữ khi thu nhỏ.
- **Đồng hồ Tròn (Luxury Analog) & Đồng hồ Số (7-Segment):** kim trôi mượt tích hợp vòng tiến độ Pomodoro Focus.
- **Taskbar Pomodoro Pill:** viên thuốc nhỏ cố định kích thước (`82×30 DIP`, số thẳng hàng `tabular-nums`, khóa chống kéo giãn) nằm gọn sát khay hệ thống kèm tooltip nổi phía trên và cửa sổ **Thống kê Tập trung**.
- **Google Calendar:** đồng bộ qua OAuth 2.0 hoặc link iCal (`.ics`), lịch tháng mini & cache offline.
- **Aquarium Mode:** đàn cá Liquid Glass bơi xuyên màn hình (`click-through`, tự tạm dừng khi fullscreen); giữ chuột trái đứng yên **5 giây** thả thức ăn cho cá ngay lập tức.
- **Auto Layout Profiles:** tự nhận diện và ghi nhớ riêng bố cục cho cấu hình 1 màn hình và 2 màn hình.

---

## ⚡ Cài đặt nhanh (Chỉ 1 cú click)

1. Vào mục **[Releases](../../releases)** và tải file **`LiquidNook-v4.4.0-Windows.zip`**.
2. Giải nén toàn bộ file ZIP ra một thư mục bất kỳ.
3. Bấm đúp **`Install-LiquidNook.bat`** và chọn **Yes** ở hộp thoại UAC (chỉ 1 lần duy nhất khi cài).

Trình cài đặt sẽ tự động:
- Kiểm tra và tự cài **.NET 10 Windows Desktop Runtime** qua `winget` nếu máy chưa có.
- Cài ứng dụng vào `C:\Program Files\LiquidNook` và ký số cục bộ (`Authenticode SHA256`) để kích hoạt **UIAccess** (giúp viền LED nổi trên cả Start Menu & Taskbar).
- Tự gom toàn bộ biểu tượng Desktop vào **Liquid Dock** và ẩn gọn icon màn hình nền.
- Tạo shortcut Start Menu / Desktop, bật tự khởi động cùng Windows và mở Liquid Nook ngay lập tức.

---

## ⌨️ Phím tắt nhanh

| Phím tắt | Chức năng |
| :--- | :--- |
| **`F10`** | Bật / Tắt nhanh **Viền LED Neon** |
| **`F9`** | Bật / Tắt **Focus Mode** (bắt đầu Pomodoro + chuyển viền `Ocean Blue` tĩnh dịu) |

---

## 🛠️ Build từ mã nguồn (Dành cho lập trình viên)

Yêu cầu: **Windows 10/11** và **.NET 10 SDK** (build 100% offline, không cần tải gói NuGet).

```powershell
# 1. Build Debug (chạy trực tiếp không cần ký số hay Program Files)
dotnet build LiquidNook.csproj -c Debug --no-restore

# 2. Build Release chuẩn UIAccess để đóng gói vào Release\app
dotnet build LiquidNook.csproj -c Release -p:EnableUiAccess=true --no-restore
```

### Cấu trúc thư mục chính
```text
LiquidNook/
├── modules/
│   ├── neon/               # GPU Direct3D 11 + HLSL + DirectComposition Neon Border & Taskbar LED
│   └── ripple/             # Event-driven Liquid Glass Click Ripple (pool 4 cửa sổ mini)
├── Release/
│   ├── Install-LiquidNook.bat
│   ├── Uninstall-LiquidNook.bat
│   ├── HUONG-DAN-CAI-DAT.txt
│   └── scripts/            # Install-LiquidNook.ps1 & Uninstall-LiquidNook.ps1
├── DesktopImportService.cs # Gom biểu tượng Desktop -> Dock & bật/tắt ẩn icon Desktop
├── GlassRingGauge.cs       # Vòng 3D Liquid Glass CPU/RAM
├── TaskbarFocusPillWindow.*# Pomodoro Pill cố định kích thước trên Taskbar
├── Aquarium*               # Chế độ bể cá & thả thức ăn 5s
├── app.uiaccess.manifest   # Manifest chính thống cho chế độ UIAccess
└── LiquidNook.csproj
```

---

## 🗑️ Gỡ cài đặt & Quyền riêng tư
- **100% chạy cục bộ:** dữ liệu ghi chú, cấu hình và lịch sử Pomodoro chỉ lưu tại `%LocalAppData%\LiquidNook`.
- **Gỡ sạch sẽ:** chạy **`Uninstall-LiquidNook.bat`** (hoặc gỡ từ *Windows Settings → Installed Apps*) để xóa ứng dụng, shortcut, mục khởi động, chứng chỉ cục bộ `CN=LiquidNook Local UIAccess` và **tự động hiện lại toàn bộ biểu tượng trên màn hình Desktop**.
