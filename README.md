# Vang Studio

Ứng dụng Windows để tạo giọng đọc tiếng Việt trên máy. Vang Studio 1.4.0 hỗ trợ nhập giọng mẫu, nghe thử từng câu, chỉnh cách đọc, xếp hàng đợi nhiều kịch bản và xuất WAV, MP3, SRT.

## Build trên Windows

Cần .NET SDK 6 và Windows x64. Chạy các lệnh sau từ thư mục repo:

```powershell
dotnet build .\GPUVoiceWpf\GPUVoiceWpf.csproj -c Release
dotnet run --project .\tests\ScriptParserTests\ScriptParserTests.csproj -c Release
dotnet publish .\GPUVoiceWpf\GPUVoiceWpf.csproj -c Release -r win-x64 --self-contained true
```

EXE nằm tại `GPUVoiceWpf/bin/Release/net6.0-windows/win-x64/publish/GPUVoice.exe`.

## Chạy với engine cục bộ

Đặt thư mục dùng chung cạnh ứng dụng dưới tên `shared`, hoặc thiết lập `VANG_SHARED_ROOT` trỏ tới một thư mục có cấu trúc sau:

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

Dùng các tệp tương ứng từ [OmniVoice GGUF](https://huggingface.co/Serveurperso/OmniVoice-GGUF). FFmpeg dùng để nhập âm mẫu và xử lý, xuất âm thanh. Để gợi ý lời của âm mẫu bằng Whisper, xem [VoiceImportService.cs](GPUVoiceWpf/VoiceImportService.cs) và [đường dẫn ASR](GPUVoiceWpf/MainWindow.xaml.cs). Chọn **Thêm giọng** để nhập mẫu WAV hoặc MP3 của bạn. Âm mẫu, model và kết quả nằm ngoài mã nguồn. Có thể đặt `VANG_DATA_ROOT` để lưu dữ liệu sang một thư mục riêng.

## Build engine OmniVoice

Checkout [OmniVoice.cpp tại commit a650381](https://github.com/ServeurpersoCom/omnivoice.cpp/commit/a650381a67905fd6ad08b323ed026b042a07b623) trong đường dẫn ngắn trên Windows. Khởi tạo submodule, áp dụng [patch của Vang](omnivoice-server-patch/omnivoice-a650381-vang.patch) bằng `git apply`, rồi dùng CMake, Visual Studio 2022 và Vulkan SDK:

```powershell
git submodule update --init
cmake -S . -B b -G "Visual Studio 17 2022" -A x64 -DGGML_VULKAN=ON -DGGML_BACKEND_DL=ON -DGGML_NATIVE=OFF
cmake --build b --config Release --target tts-server
```

Chép `tts-server.exe` và các DLL GGML từ `b/Release` vào `runtime`. Tạo `runtime/device-flag.txt` để Vang biết engine này hỗ trợ `--device`. File có thể chứa dòng `--device supported`.

Giấy phép của OmniVoice.cpp được giữ trong [LICENSE-omnivoice.txt](omnivoice-server-patch/LICENSE-omnivoice.txt). Model và các công cụ bên thứ ba có giấy phép riêng.
