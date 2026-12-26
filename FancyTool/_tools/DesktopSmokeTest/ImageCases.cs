using Avalonia.Platform.Storage;
using FancyToolAva.Services;
using FancyToolAva.ViewModels;
using SkiaSharp;

namespace DesktopSmokeTest;

internal static partial class Program
{
    private static async Task ImageCases()
    {
        await Case("image-jpeg-orientation", async dir =>
        {
            using var bitmap = new SKBitmap(48, 32);
            using (var canvas = new SKCanvas(bitmap))
            using (var paint = new SKPaint())
            {
                SKColor[] colors = [SKColors.Red, SKColors.Lime, SKColors.Blue, SKColors.White];
                for (int i = 0; i < 4; i++)
                {
                    paint.Color = colors[i];
                    canvas.DrawRect(i % 2 * 24, i / 2 * 16, 24, 16, paint);
                }
            }
            using var encoded = bitmap.Encode(SKEncodedImageFormat.Jpeg, 100);
            byte[] jpg = encoded.ToArray();
            using var reference = SKBitmap.Decode(jpg);
            int[] corner = [0, 1, 3, 2, 0, 2, 3, 1];
            for (byte i = 1; i <= 8; i++)
            {
                byte[] exif = Convert.FromHexString("FFE1002245786966000049492A0008000000010012010300010000000100000000000000");
                exif[28] = i;
                byte[] test = [0xFF, 0xD8, .. exif, .. jpg.AsSpan(2)];
                string src = Path.Combine(dir, $"{i}.jpg");
                File.WriteAllBytes(src, test);
                using var preview = SKBitmap.Decode(await Images.LoadPreviewPngAsync(src));
                int k = corner[i - 1];
                Check(preview.Width == (i <= 4 ? 48 : 32) && preview.Height == (i <= 4 ? 32 : 48), $"EXIF {i} shape");
                Check(preview.GetPixel(3, 3) == reference.GetPixel(k % 2 == 0 ? 3 : 44, k / 2 == 0 ? 3 : 28),
                    $"EXIF {i} top-left color");
            }
        });
        await Case("image-truncated-input-rejected", async dir =>
        {
            string src = MakeImage(dir);
            byte[] valid = File.ReadAllBytes(src);
            File.WriteAllBytes(src, valid[..(valid.Length / 2)]);
            string output = CreateFile(dir, "output.png", "prior");
            await Reject(Images.ConvertImageFormatAsync(src, output, "png"));
            Check(File.ReadAllText(output) == "prior", "accepted incomplete input");
        });
        await Case("image-large-file-editor-and-full-save", async dir =>
        {
            string base64Path = Path.Combine(dir, "input.txt");
            string output = Path.Combine(dir, "saved.png");
            using var vm = new Img2Base64ViewModel(Images, new Picker { Source = base64Path, SavePath = output }, new Notices());
            using var bitmap = new SKBitmap(768, 384, SKColorType.Bgra8888, SKAlphaType.Opaque);
            new Random(42).NextBytes(bitmap.GetPixelSpan());
            using var image = bitmap.Encode(SKEncodedImageFormat.Png, 100);
            string text = Convert.ToBase64String(image.ToArray());
            File.WriteAllText(base64Path, "not encoded");
            await vm.DecodeFromFileCommand.ExecuteAsync(null);
            Check(!vm.HasPreview && !vm.IsBusy && !vm.SaveDecodedImageCommand.CanExecute(null), "bad file was accepted");
            File.WriteAllText(base64Path, text);
            await vm.DecodeFromFileCommand.ExecuteAsync(null);
            Check(vm.HasPreview && vm.Base64Input == text && vm.Input.IsPreview && vm.Input.EditableText.Length == 0
                && vm.Input.Preview.Length < 1024 && text.Length > 1_000_000, "large file input was lost or passed to TextBox");
            vm.Input.ClearCommand.Execute(null);
            Check(vm.Base64Input.Length == 0 && vm.HasPreview, "editing input changed decoded output");
            File.Delete(base64Path);
            await vm.SaveDecodedImageCommand.ExecuteAsync(null);
            using var saved = SKBitmap.Decode(output);
            using var original = SKBitmap.Decode(image);
            Check(saved.Width == original.Width && saved.Height == original.Height
                && saved.Pixels.SequenceEqual(original.Pixels), "saved image did not match full input");
        });
        await Case("image-text-command-refresh", _ =>
        {
            var vm = new Img2Base64ViewModel(Images, new Picker(), new Notices());
            int updates = 0;
            vm.DecodeCommand.CanExecuteChanged += (_, _) => updates++;
            vm.Base64Input = "aGVsbG8=";
            Check(updates > 0 && vm.DecodeCommand.CanExecute(null), "typed text did not enable decode");
            vm.Base64Input = "";
            Check(updates > 1 && !vm.DecodeCommand.CanExecute(null), "empty text did not disable decode");
            return Task.CompletedTask;
        });
        await Case("image-save-full-resolution", async dir =>
        {
            string path = Path.Combine(dir, "output.png");
            var vm = new Img2Base64ViewModel(Images, new Picker { SavePath = path }, new Notices());
            using var bitmap = new SKBitmap(2400, 120);
            bitmap.Erase(SKColors.Lime);
            using var encoded = bitmap.Encode(SKEncodedImageFormat.Png, 100);
            vm.Base64Input = "data:image/png;base64," + Convert.ToBase64String(encoded.ToArray());
            await vm.DecodeCommand.ExecuteAsync(null);
            Check(vm.ImagePreview?.PixelSize.Width == 1920, "preview size");
            vm.Base64Input = "";
            await vm.SaveDecodedImageCommand.ExecuteAsync(null);
            using var saved = SKBitmap.Decode(path);
            Check(saved is { Width: 2400, Height: 120 }, $"saved {saved?.Width}x{saved?.Height}");
            Check(saved!.GetPixel(2399, 119) == SKColors.Lime, "last pixel");
        });
        await Case("image-decode-replaces-source", async dir =>
        {
            var vm = new Img2Base64ViewModel(Images, new Picker(), new Notices());
            string src = MakeImage(dir);
            await vm.LoadImageFromPathAsync(src);
            Check(vm.EncodeCommand.CanExecute(null), "encode disabled");
            vm.Base64Input = Convert.ToBase64String(File.ReadAllBytes(src));
            await vm.DecodeCommand.ExecuteAsync(null);
            Check(string.IsNullOrEmpty(vm.ImagePath) && !vm.EncodeCommand.CanExecute(null), "stale path");
            vm.Base64Input = "bad";
            await vm.DecodeCommand.ExecuteAsync(null);
            Check(!vm.IsBusy && vm.ImagePreview == null && !vm.SaveDecodedImageCommand.CanExecute(null), "saved stale preview");
            await vm.LoadImageFromPathAsync(src);
            Check(!vm.IsBusy && vm.ImagePreview != null, "could not retry");
        });
        await Case("image-failed-load-does-not-commit-path", async dir =>
        {
            var vm = new Img2Base64ViewModel(Images, new Picker(), new Notices());
            await vm.LoadImageFromPathAsync(CreateFile(dir, "bad.png", "not a PNG"));
            Check(!vm.IsBusy && vm.ImagePreview == null && !vm.EncodeCommand.CanExecute(null), "unreadable image selected");
        });
    }

    private sealed class Picker : IFileDialogService
    {
        public string? SavePath { get; set; }
        public string? Source { get; init; }
        public Task<string?> PickOpenFileAsync(string title, IReadOnlyList<FilePickerFileType>? filters = null) =>
            Task.FromResult(Source);
        public Task<IReadOnlyList<string>?> PickOpenFilesAsync(string title, IReadOnlyList<FilePickerFileType>? filters = null) =>
            Task.FromResult<IReadOnlyList<string>?>(Source != null ? [Source] : null);
        public Task<string?> PickSaveFileAsync(string title, string? defaultFileName = null, IReadOnlyList<FilePickerFileType>? filters = null) =>
            Task.FromResult(SavePath);
        public Task<string?> PickFolderAsync(string title) => Task.FromResult(SavePath);
        public void OpenInExplorer(string folderPath) { }
    }
}
