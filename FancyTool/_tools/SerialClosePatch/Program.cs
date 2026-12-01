using System.IO.Compression;
using System.Security.Cryptography;
using System.Xml.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Mono.Cecil.Rocks;

const string upstreamVersion = "10.0.11";
const string privateVersion = "10.0.11-fancytool-noflush.1";
const string windowsAsset = "runtimes/win/lib/net10.0/System.IO.Ports.dll";
const string switchName = "FancyTool.SerialPort.SkipCloseFlush";
const string dllHash = "9D694A86E9894A37D12972C8CB673198D569450F29DD53C84D6170A12FEFCD39";

if (args.Length != 2)
{
    Console.Error.WriteLine("用法：SerialClosePatch <System.IO.Ports.10.0.11.nupkg> <输出目录>");
    return 1;
}

using var upstream = ZipFile.OpenRead(args[0]);
var upstreamAsset = upstream.GetEntry(windowsAsset) ?? throw new InvalidDataException($"缺少 {windowsAsset}");
using var inputDll = new MemoryStream();
using (var input = upstreamAsset.Open())
{
    input.CopyTo(inputDll);
}

string actualHash = Convert.ToHexString(SHA256.HashData(inputDll.ToArray()));
if (!string.Equals(actualHash, dllHash, StringComparison.Ordinal))
{
    throw new InvalidDataException($"Windows 运行时程序集的 SHA-256 不匹配。实际 {actualHash}");
}

inputDll.Position = 0;
using var assembly = AssemblyDefinition.ReadAssembly(inputDll);
var module = assembly.MainModule;
var serialPort = module.GetType("System.IO.Ports.SerialPort");
var serialStream = module.GetType("System.IO.Ports.SerialStream");
var shouldSkip = AddGuard(module, serialStream, switchName);

PatchDispose(serialPort, shouldSkip);
PatchDispose(serialStream, shouldSkip);

module.Attributes &= ~ModuleAttributes.StrongNameSigned;
using var patchedDll = new MemoryStream();
assembly.Write(patchedDll, new WriterParameters { DeterministicMvid = true });

string outputDirectory = Path.GetFullPath(args[1]);
Directory.CreateDirectory(outputDirectory);
string outputPath = Path.Combine(outputDirectory, $"System.IO.Ports.{privateVersion}.nupkg");
using var packageFile = new FileStream(outputPath, FileMode.Create, FileAccess.Write);
using (var package = new ZipArchive(packageFile, ZipArchiveMode.Create))
{
    foreach (var entry in upstream.Entries)
    {
        if (entry.FullName == ".signature.p7s")
        {
            continue;
        }

        var newEntry = package.CreateEntry(entry.FullName, CompressionLevel.Optimal);
        newEntry.LastWriteTime = entry.LastWriteTime;
        using var output = newEntry.Open();
        using var input = entry.Open();
        if (entry.FullName == windowsAsset)
        {
            patchedDll.Position = 0;
            patchedDll.CopyTo(output);
        }
        else if (string.Equals(entry.FullName, "System.IO.Ports.nuspec", StringComparison.OrdinalIgnoreCase))
        {
            UpdatePackageMetadata(input, output, upstreamVersion, privateVersion, switchName);
        }
        else
        {
            input.CopyTo(output);
        }
    }
}

Console.WriteLine(outputPath);
return 0;

static MethodDefinition AddGuard(ModuleDefinition module, TypeDefinition owner, string name)
{
    var runtime = module.AssemblyReferences.Single(reference => reference.Name == "System.Runtime");
    var appContext = new TypeReference("System", "AppContext", module, runtime);
    var tryGetSwitch = new MethodReference("TryGetSwitch", module.TypeSystem.Boolean, appContext);
    tryGetSwitch.Parameters.Add(new ParameterDefinition(module.TypeSystem.String));
    tryGetSwitch.Parameters.Add(new ParameterDefinition(new ByReferenceType(module.TypeSystem.Boolean)));
    var guard = new MethodDefinition("ShouldSkipFancyToolCloseFlush",
        MethodAttributes.Assembly | MethodAttributes.Static | MethodAttributes.HideBySig,
        module.TypeSystem.Boolean);
    var enabled = new VariableDefinition(module.TypeSystem.Boolean);
    guard.Body.Variables.Add(enabled);
    guard.Body.InitLocals = true;

    var il = guard.Body.GetILProcessor();
    var disabled = il.Create(OpCodes.Ldc_I4_0);
    il.Emit(OpCodes.Ldstr, name);
    il.Emit(OpCodes.Ldloca_S, enabled);
    il.Emit(OpCodes.Call, tryGetSwitch);
    il.Emit(OpCodes.Brfalse_S, disabled);
    il.Emit(OpCodes.Ldloc_0);
    il.Emit(OpCodes.Ret);
    il.Append(disabled);
    il.Emit(OpCodes.Ret);
    owner.Methods.Add(guard);
    return guard;
}

static void PatchDispose(TypeDefinition owner, MethodDefinition guard)
{
    var dispose = owner.Methods.Single(method => method.Name == "Dispose"
        && method.HasThis && method.ReturnType.MetadataType == MetadataType.Void
        && method.Parameters.Count == 1 && method.Parameters[0].ParameterType.MetadataType == MetadataType.Boolean);
    var body = dispose.Body;
    body.SimplifyMacros();
    var flush = body.Instructions.Single(instruction => instruction.OpCode == OpCodes.Callvirt
        && instruction.Operand is MethodReference called && called.DeclaringType.FullName == "System.IO.Stream"
        && called.Name == "Flush" && called.HasThis && called.Parameters.Count == 0
        && called.ReturnType.MetadataType == MetadataType.Void);
    var receiver = flush.Previous;
    if (owner.Name == "SerialPort")
    {
        if (receiver.OpCode != OpCodes.Ldfld
            || receiver.Operand is not FieldReference { Name: "_internalSerialStream" })
        {
            throw new InvalidDataException("SerialPort.Dispose 的 Flush 接收对象不匹配。");
        }

        receiver = receiver.Previous;
    }

    if (receiver.OpCode != OpCodes.Ldarg || receiver.Operand != body.ThisParameter
        || flush.Next is null
        || body.Instructions.Any(instruction => instruction.Operand == receiver
            || instruction.Operand is Instruction[] targets && targets.Contains(receiver))
        || body.ExceptionHandlers.Any(handler => handler.TryStart == receiver || handler.TryEnd == receiver
            || handler.HandlerStart == receiver || handler.HandlerEnd == receiver || handler.FilterStart == receiver))
    {
        throw new InvalidDataException($"{owner.Name}.Dispose 的分支位置不匹配。");
    }

    var il = body.GetILProcessor();
    il.InsertBefore(receiver, il.Create(OpCodes.Call, guard));
    il.InsertBefore(receiver, il.Create(OpCodes.Brtrue, flush.Next));
    body.OptimizeMacros();
}

static void UpdatePackageMetadata(Stream input, Stream output, string expectedVersion,
    string patchedVersion, string name)
{
    var document = XDocument.Load(input);
    var root = document.Root ?? throw new InvalidDataException("缺少 NuGet 包元数据。");
    var ns = root.Name.Namespace;
    var metadata = root.Element(ns + "metadata") ?? throw new InvalidDataException("缺少 NuGet 包元数据。");
    var version = metadata.Element(ns + "version");
    if (metadata.Element(ns + "id")?.Value != "System.IO.Ports" || version?.Value != expectedVersion)
    {
        throw new InvalidDataException("NuGet 包 ID 或版本不匹配。");
    }

    version.Value = patchedVersion;
    var description = metadata.Element(ns + "description") ?? throw new InvalidDataException("缺少 NuGet 包描述。");
    description.Value = $"FancyTool application-private Windows diagnostic derivative; not a Microsoft-signed package. "
        + $"Windows close calls skip Flush only when {name} is enabled.\n\n" + description.Value;
    document.Save(output);
}
