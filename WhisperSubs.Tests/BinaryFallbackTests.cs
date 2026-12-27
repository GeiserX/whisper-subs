using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Xml.Serialization;
using Microsoft.Extensions.Logging.Abstractions;
using WhisperSubs.Configuration;
using WhisperSubs.Setup;
using Xunit;

namespace WhisperSubs.Tests;

public class BinaryFallbackTests
{
    private static BinaryProblem Missing(string library)
        => new($"Missing {library}.", "Install it in your container.", library);

    [Fact]
    public void Note_MissingOpenMp_NamesBothBuildsTheReasonAndTheFix()
    {
        Assert.Equal(
            "You chose CPU Only. It does not start on this server: missing libgomp.so.1. "
            + "CPU (Compatibility) was installed instead. "
            + "To use CPU Only, install libgomp1 in the container (apt install libgomp1) and download it again.",
            BinaryFallback.Note(BinaryCatalog.Variants, "cpu", Missing("libgomp.so.1"), "noavx"));
    }

    [Fact]
    public void Note_TwoSteps_NamesTheFirstChoiceItsOwnReasonAndTheLastBuild()
    {
        Assert.Equal(
            "You chose NVIDIA CUDA 12. It does not start on this server: missing libcuda.so.1. "
            + "CPU (Compatibility) was installed instead.",
            BinaryFallback.Note(BinaryCatalog.Variants, "cuda12", Missing("libcuda.so.1"), "noavx"));
    }

    // Installing a library cannot give the CPU new instructions, and one library is not all a GPU build needs.
    [Theory]
    [InlineData("cpu", null)]
    [InlineData("cpu", "libstdc++.so.6")]
    [InlineData("vulkan", "libgomp.so.1")]
    [InlineData("vulkan", "libvulkan.so.1")]
    public void Note_OffersNoInstall_WhenThatMayNotHelp(string chosen, string? library)
    {
        var problem = library == null ? new BinaryProblem("This CPU does not support AVX2 instructions.") : Missing(library);

        Assert.EndsWith(" was installed instead.", BinaryFallback.Note(BinaryCatalog.Variants, chosen, problem, "noavx"));
    }

    [Fact]
    public void Note_ProblemAfterTheStart_DoesNotSayItCannotStart()
    {
        Assert.Equal(
            "You chose Vulkan (Intel / AMD / NVIDIA). It does not work on this server: crispasr failed a Canary inference "
            + "on silence with exit code 1: ggml_vulkan: no devices found. CPU Only was installed instead.",
            BinaryFallback.Note(
                CrispAsrCatalog.LinuxX64Variants,
                "vulkan",
                CrispAsrSetupService.DescribeProbeFailure(1, "ggml_vulkan: no devices found\n", "vulkan", "a Canary inference on silence")!,
                "cpu"));
    }

    // A control character from a program's stderr would make saving the whole configuration fail.
    [Fact]
    public void Note_WithTerminalCodesInTheReason_CanBeSavedAndReadBack()
    {
        var note = BinaryFallback.Note(
            RoformerCatalog.Variants, "cuda12", new BinaryProblem("Exited: \u001b[31mno\r\n  device\u001b[0m"), "cpu");
        Assert.Contains("exited: [31mno device [0m. CPU Only was", note);

        var serializer = new XmlSerializer(typeof(PluginConfiguration));
        using var writer = new StringWriter();
        serializer.Serialize(writer, new PluginConfiguration
        {
            WhisperBinaryFallbackNote = note,
            VocalSeparationBinaryFallbackNote = note,
            CrispAsrBinaryFallbackNote = note
        });
        var restored = (PluginConfiguration)serializer.Deserialize(new StringReader(writer.ToString()))!;

        Assert.Equal(note, restored.WhisperBinaryFallbackNote);
        Assert.Equal(note, restored.VocalSeparationBinaryFallbackNote);
        Assert.Equal(note, restored.CrispAsrBinaryFallbackNote);
    }

    [Theory]
    [InlineData("noavx", "/data/whisper/whisper-cli", "CPU (Compatibility)")]
    [InlineData("noavx", "/data/whisper/../whisper/whisper-cli", "CPU (Compatibility)")]
    [InlineData("noavx", "/usr/local/bin/whisper-cli", "")]   // a manual path
    [InlineData("noavx", null, "")]                           // found in PATH, or not at all
    [InlineData("retired", "/data/whisper/whisper-cli", "")]  // a build this release no longer has
    [InlineData("", "/data/whisper/whisper-cli", "")]         // downloaded before the variant was recorded
    public void InstalledName_OnlyForTheFileThePluginDownloaded(string variant, string? path, string expected)
    {
        Assert.Equal(expected, BinaryFallback.InstalledName(BinaryCatalog.Variants, variant, path, "/data/whisper/whisper-cli"));
    }

    [Theory]
    [InlineData("printf 'x: error while loading shared libraries: libgomp.so.1: cannot open' >&2\nexit 127\n", "Missing libgomp.so.1.", "libgomp.so.1")]
    [InlineData("exit 132\n", "The binary crashed on launch (illegal instruction). This CPU likely lacks an instruction set (e.g. AVX) the build requires.", null)]
    public void WhisperValidateBinary_ReasonSaysOnlyWhatIsWrong(string script, string reason, string? library)
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return;

        var root = Directory.CreateTempSubdirectory("whisper-validate-").FullName;
        try
        {
            var binary = Path.Combine(root, "whisper-cli");
            File.WriteAllText(binary, "#!/bin/sh\n" + script);
            File.SetUnixFileMode(binary, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            var problem = new WhisperSetupService(NullLogger.Instance, root).ValidateBinary(binary, "noavx");

            Assert.Equal(reason, problem?.Reason);
            Assert.Equal(library, problem?.MissingLibrary);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void WhisperValidateBinary_RejectsAFileThatCannotBeStarted()
    {
        var root = Directory.CreateTempSubdirectory("whisper-validate-").FullName;
        try
        {
            var problem = new WhisperSetupService(NullLogger.Instance, root).ValidateBinary(Path.Combine(root, "missing-cli"), "noavx");

            Assert.StartsWith("The binary could not be started: ", problem?.Reason);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
