using FancyToolAva.Models;
using FancyToolAva.ViewModels;
using FancyToolAva.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace DesktopSmokeTest;

internal static partial class Program
{
    private static async Task FolderTitleCases()
    {
        await Case("folder-empty-filter-invalidation", async dir =>
        {
            using var vm = new FolderCompareViewModel(new FolderCompareService(NullLogger<FolderCompareService>.Instance),
                new Picker(), new Notices(), States());
            Check(!vm.CompareCommand.CanExecute(null), "missing inputs allowed");
            vm.SourceFolder = Directory.CreateDirectory(Path.Combine(dir, "left")).FullName;
            vm.TargetFolder = Directory.CreateDirectory(Path.Combine(dir, "right")).FullName;
            await vm.CompareCommand.ExecuteAsync(null);
            Check(vm.ShowPlaceholder && vm.StatusText == LocalizationRegistry.Get("FolderCompare.Status_NoFiles"), "empty result");
            CreateFile(vm.SourceFolder, "same", "ok");
            CreateFile(vm.TargetFolder, "same", "ok");
            await vm.CompareCommand.ExecuteAsync(null);
            vm.DifferencesOnly = true;
            Check(vm.HasResults && vm.ShowPlaceholder && vm.Placeholder == LocalizationRegistry.Get("FolderCompare.Status_NoDifferences"), "empty filter");
            CreateFile(vm.SourceFolder, "different", "other");
            await vm.CompareCommand.ExecuteAsync(null);
            Check(vm.VisibleResults.Single().RelativePath == "different", "wrong differences");
            vm.DifferencesOnly = false;
            Check(vm.VisibleResults.Count == 2, "full list lost");
            vm.UseHashComparison = false;
            Check(!vm.HasResults && !vm.CompareCommand.CanExecute(null), "stale comparison shown after options changed");
        });
        await Case("folder-title-tag-and-non-audio", async dir =>
        {
            string a = Path.Combine(dir, "a");
            string b = Path.Combine(dir, "b");
            CreateFile(a, "plain.txt", "1");
            CreateFile(b, "plain.txt", "2");
            string file = Path.Combine(a, "pair.wav");
            string other = Path.Combine(b, "pair.wav");
            // 8 kHz、单声道、16 位 PCM，先写无标签的短静音，再用实际的 ATL 添加标题。
            using (var writer = new BinaryWriter(File.Create(file)))
            {
                writer.Write("RIFF"u8);
                writer.Write(1636);
                writer.Write("WAVEfmt "u8);
                writer.Write(16);
                writer.Write((short)1);
                writer.Write((short)1);
                writer.Write(8000);
                writer.Write(16000);
                writer.Write((short)2);
                writer.Write((short)16);
                writer.Write("data"u8);
                writer.Write(1600);
                writer.Write(new byte[1600]);
            }
            File.Copy(file, other);
            var service = new FolderCompareService(NullLogger<FolderCompareService>.Instance);
            var pair = (await service.CompareFoldersAsync(a, b, false, true)).Single();
            Check(pair.State == CompareState.Match && pair.SourceDetail == "pair" && pair.TargetDetail == "pair", "no title fallback");
            var original = new ATL.Track(file) { Title = "source title" };
            var changed = new ATL.Track(other) { Title = "different title" };
            Check(original.Save() && changed.Save(), "write WAV tags");
            pair = (await service.CompareFoldersAsync(a, b, false, true)).Single();
            Check(pair.State == CompareState.Different && pair.SourceDetail == "source title" && pair.TargetDetail == "different title", "wrong title comparison");
            var all = await service.CompareFoldersAsync(a, b, true, true);
            Check(all.Count == 2 && all.All(row => row.State == CompareState.Different), "hash mode skipped files");
        });
    }
}
