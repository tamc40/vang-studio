# Vang Studio

**Tạo giọng đọc tiếng Việt trên Windows cho video review, bài thuyết minh và nội dung dài.** Nhập kịch bản, chọn giọng từ âm mẫu của bạn, nghe thử từng câu rồi xuất âm thanh và phụ đề. Vang Studio xử lý văn bản và âm thanh tại máy bằng OmniVoice.cpp.

> Vang Studio is a native Windows app for local Vietnamese text-to-speech. It supports voice references, pronunciation rules, sentence previews, a render queue, and WAV, MP3, and SRT export.

Phiên bản trong repo là **1.4.0**. Xem [tính năng](#tính-năng), [cách sử dụng](#cách-sử-dụng) hoặc [hướng dẫn build](#build-trên-windows).

## Tính năng

| Tính năng | Cách dùng |
| --- | --- |
| **Nhập giọng từ âm mẫu** | Chọn MP3 hoặc WAV, nghe lại và nhập lời trong đoạn mẫu. Whisper cục bộ có thể gợi ý lời để bạn chỉnh trước khi lưu. |
| **Chỉnh cách đọc tiếng Việt** | Xem trước văn bản gửi tới engine, sửa cách phát âm tên riêng theo từng dự án. App chuẩn hóa một số dạng ngày, giờ và tiền Việt. |
| **Điều chỉnh biểu cảm và nhịp** | Dùng tag như `[happy]`, `[excited]`, `[whispering]`. Có thể chỉnh tốc độ, seed, số bước và khoảng nghỉ giữa các câu. Mức độ thể hiện tùy giọng và nội dung. |
| **Thử và sửa từng câu** | Nghe câu đầu hoặc phần đang chọn. Trong tab **Sửa từng câu**, có thể tạo lại một câu, nghe các lần đọc và chọn bản dùng cho toàn bài. |
| **Xếp hàng đợi và tiếp tục** | Soạn bài mới trong khi engine đang đọc. Bài chờ chạy theo thứ tự và giữ giọng, kịch bản, thiết lập lúc gửi. Các bài chờ thuộc phiên đang mở. Bài đang làm có thể dừng sau một đoạn rồi tiếp tục từ các đoạn đã lưu. |
| **Xuất âm thanh và phụ đề** | Lưu WAV hoặc MP3 để đưa vào trình dựng video. SRT có mốc thời gian theo từng đoạn đọc. |
| **Tự chọn thiết bị** | Engine ưu tiên GPU tương thích qua Vulkan. Tab **Hiệu năng** có chế độ CPU khi cần và phép đo để so cấu hình trên máy. |

## Cách sử dụng

1. Mở ứng dụng sau khi đã bố trí [engine và model](#chạy-với-engine-cục-bộ). Đợi trạng thái **Engine sẵn sàng**.
2. Chọn **Thêm giọng**, mở đoạn âm mẫu rõ tiếng rồi kiểm tra lời trong mẫu. Chọn giọng vừa lưu.
3. Dán kịch bản hoặc mở tệp TXT. Bấm **Thử câu đầu** để nghe trước. Nếu tên riêng nghe sai, mở **Cách đọc & từ điển dự án** hoặc sửa riêng câu đó trong tab **Sửa từng câu**.
4. Bấm **Tạo toàn bài**. Nếu muốn xử lý bài khác trong lúc chờ, soạn bài kế tiếp rồi bấm **Thêm vào hàng đợi**.
5. Nghe lại kết quả, sau đó bấm **Lưu WAV/MP3**. Trong hộp thoại lưu, bạn có thể chọn WAV, MP3 hoặc SRT.

Dán đoạn sau để thử hai kiểu đọc.

```text
[happy] Xin chào! Hôm nay mình sẽ giới thiệu một góc nhỏ rất đáng ghé.
[whispering] Nhìn kỹ nhé, ngay sau hàng cây là lối vào.
```

## Hiệu năng trên Windows

Trong một phép thử của Vang Studio 1.4.0 trên **AMD Radeon RX 6600**, engine OmniVoice.cpp mới xử lý một đoạn tiếng Việt có thời lượng đọc khoảng 6 giây ở 12 bước trong **2,28–2,29 giây** sau lượt làm nóng. Engine trước mất **16,03–23,87 giây** ở hai lượt tương ứng. Tốc độ thực tế phụ thuộc vào phần cứng, model, nội dung và số bước.

## Build trên Windows

Cần Windows x64 và .NET SDK 6. Bản build tạo EXE tự chứa .NET runtime.

```powershell
git clone https://github.com/tamc40/vang-studio.git
cd vang-studio
dotnet build .\GPUVoiceWpf\GPUVoiceWpf.csproj -c Release
dotnet run --project .\tests\ScriptParserTests\ScriptParserTests.csproj -c Release
dotnet publish .\GPUVoiceWpf\GPUVoiceWpf.csproj -c Release -r win-x64 --self-contained true
```

EXE nằm tại `GPUVoiceWpf/bin/Release/net6.0-windows/win-x64/publish/GPUVoice.exe`.

## Chạy với engine cục bộ

Tạo thư mục `shared` cạnh EXE, hoặc đặt biến môi trường `VANG_SHARED_ROOT` trỏ đến thư mục dùng chung của bạn. Bố trí các tệp theo cây thư mục bên dưới.

```text
shared/
  models/
    omnivoice-base-Q8_0.gguf
    omnivoice-tokenizer-Q8_0.gguf
  runtime/
    ffmpeg.exe
    tts-server.exe
    ggml.dll
    ggml-base.dll
    ggml-cpu.dll
    ggml-vulkan.dll
    device-flag.txt
```

1. Tải hai tệp Q8_0 đúng tên trong sơ đồ vào `models/`. Model ngôn ngữ và bộ mã hóa âm thanh chiếm tổng cộng khoảng 945 MB. [Tệp OmniVoice GGUF](https://huggingface.co/Serveurperso/OmniVoice-GGUF/tree/main)
2. Build engine theo mục bên dưới và đặt EXE cùng các DLL vào `runtime/`. Đặt `ffmpeg.exe` tại đây để nhập âm mẫu, đổi nhịp và xuất MP3. [FFmpeg](https://ffmpeg.org/download.html)
3. Có thể thêm Whisper để gợi ý lời của âm mẫu. Ứng dụng tìm `whisper-cli.exe` trong `runtime/voice-import-asr/whisper-v1.9.2/Release/` và `ggml-small-q5_1.bin` trong `runtime/voice-import-asr/`. [whisper.cpp](https://github.com/ggml-org/whisper.cpp)

Đặt `VANG_DATA_ROOT` nếu muốn lưu giọng mẫu, dự án và đầu ra vào một thư mục riêng. Các dữ liệu này và trọng số model nằm ngoài repo.

## Build engine OmniVoice

Chuẩn bị CMake, Visual Studio 2022 hoặc Build Tools có bộ công cụ C++, và Vulkan SDK. Clone Vang Studio ở đường dẫn ngắn, chẳng hạn `C:\dev\vang-studio`. Chạy các lệnh dưới đây từ thư mục Vang Studio để tạo repo engine bên cạnh.

```powershell
$vangPatch = Join-Path (Get-Location) 'omnivoice-server-patch\omnivoice-a650381-vang.patch'
cd ..
git clone https://github.com/ServeurpersoCom/omnivoice.cpp.git
cd omnivoice.cpp
git checkout a650381a67905fd6ad08b323ed026b042a07b623
git submodule update --init
git apply $vangPatch
cmake -S . -B b -G "Visual Studio 17 2022" -A x64 -DGGML_VULKAN=ON -DGGML_BACKEND_DL=ON -DGGML_NATIVE=OFF
cmake --build b --config Release --target tts-server --parallel 4
```

Chép `tts-server.exe` và bốn DLL GGML từ `b/Release` vào `shared/runtime/` của ứng dụng. Tạo tệp `device-flag.txt` cùng thư mục với nội dung `--device supported` để Vang dùng đúng tham số chọn thiết bị.

## Thành phần và phản hồi

- [`GPUVoiceWpf/`](GPUVoiceWpf/) chứa ứng dụng desktop C# và WPF.
- [`omnivoice-server-patch/`](omnivoice-server-patch/) chứa patch để engine nhận số bước từ Vang, chia đoạn dài và hiển thị thiết bị đang chạy. [Giấy phép OmniVoice.cpp](omnivoice-server-patch/LICENSE-omnivoice.txt)
- [`tests/`](tests/) có các bài kiểm thử phân đoạn văn bản, phát âm, lưu dự án và xử lý âm thanh.

Model OmniVoice GGUF được phát hành theo giấy phép **CC BY-NC 4.0**. [Điều khoản của model](https://huggingface.co/Serveurperso/OmniVoice-GGUF)

Bạn có thể báo lỗi hoặc đề xuất tính năng qua [GitHub Issues](https://github.com/tamc40/vang-studio/issues). Nếu Vang Studio hữu ích với bạn, hãy bấm **Star** để lưu repo.
