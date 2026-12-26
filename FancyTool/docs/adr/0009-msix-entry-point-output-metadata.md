# Build the isolated MSIX application and its dependencies

> 2026-12-26 补充。默认 MSIX 目录保持原样。显式指定 `ArtifactsPath` 时，DesktopBridge 需根据入口工程元数据修正发布目录。最新隔离构建、真实包和开发配方验证见[发布脚本与安装包复核](../packaging-review-2026-12-26.md)。

> 2026-10-31 更正：本文后段将 `FancyTool.FancyTool` 视为商店包名的判断已被真实商品目录与已购许可实测推翻；实际应为 `SennpaiStudio.---modbus`。见 [ADR 0017](0017-store-package-identity.md)。其余输出隔离及构建依赖决策仍保留。

On 2026-10-16 an actual Debug/x64 build with
`BuildingInsideVisualStudio=true` reproduced the missing
`EntryPointExe FancyToolAva.exe` error at DesktopBridge's package file collection.
Visual Studio builds the solution's ordinary app evaluation, while the MSIX
reference uses `FancyToolMsixBuild=true` and separate `bin/msix` / `obj/msix`
directories. DesktopBridge normally skips building its dependent projects inside
the IDE. Consequently the isolated apphost may never have been generated.
Metadata-only path checks cannot prove the required executable exists.

The packaging project now sets `WapAlwaysBuildDependentProjects=true`. Its app
reference additionally sets `BuildingInsideVisualStudio=false` and
`BuildProjectReferences=true`: the isolated publish must build its own complete
dependency graph, including Lyricify, instead of relying on the IDE's ordinary
dependency outputs. Merely forcing the app's publish without its dependencies
produced CS0006 for the isolated Lyricify reference assembly. Both flags are
scoped to the MSIX reference. The existing managed apphost configuration remains
in place. No custom output-metadata rewriting target is needed.

Actual Release package generation also exposed two independent packaging
errors. Package `Properties/DisplayName` must match a reserved name in the
repository's StoreAssociation file; it now uses the first reserved name. The
Start-menu `VisualElements/DisplayName` is unchanged. Temporary store certificate
generation now follows `AppxPackageSigningEnabled`, avoiding a cleanup task with
an empty certificate thumbprint for the configured unsigned build.

Validation used VS 18's full-framework MSBuild, the stable .NET 10 SDK, and the
real Build/Publish/package targets:

```powershell
& 'C:/Program Files/Microsoft Visual Studio/18/Professional/MSBuild/Current/Bin/MSBuild.exe' `
  FancyToolAva.Msix/FancyToolAva.Msix.wapproj -nologo -m:1 `
  -p:Configuration=Debug -p:Platform=x64 -p:BuildingInsideVisualStudio=true

& 'C:/Program Files/Microsoft Visual Studio/18/Professional/MSBuild/Current/Bin/MSBuild.exe' `
  FancyToolAva.Msix/FancyToolAva.Msix.wapproj -restore -nologo -m:1 `
  -p:Configuration=Release -p:Platform=x64
```

Both builds exited 0. The Release build generated unsigned MSIX, MSIXBundle, and
store-upload artifacts. Archive inspection resolved the manifest executable to
`FancyToolAva/FancyToolAva.exe`, checked its PE signature, and matched the SHA-256
of both the packaged executable and main DLL against the actual isolated build.
The six FFmpeg runtime DLLs and runtimeconfig are present. The bundle's embedded
MSIX hash matches the inspected standalone MSIX. No package was installed.

已入库的验证摘要已迁至本地 [verification.json](../../../.qa/git-history-cleanup-2026-10-17/evidence/msix-build-2026-10-16/verification.json)。
历史 IDE 失败、构建成功和 Release 打包日志及原始 binlog 保留在原验证机器的 `.qa/msix-fix-2026-10-16/`；这些日志从未入库，本机没有副本。

## 2026-10-22 补充：签名打包会启用商店保留名校验

前文「`Properties/DisplayName` 取第一条保留名」不是可有可无的样式选择，而是签名打包的硬性约束。把 `AppxPackageSigningEnabled` 打开、`PackageCertificateThumbprint` 指向真实证书后，`Microsoft.Build.AppxPackage` 会拿 `Package.StoreAssociation.xml` 里 `ProductReservedInfo/ReservedNames` 的名字校验清单，`Properties/DisplayName` 不在其中就报「Properties 元素的 DisplayName 元素必须具有应用程序名称值」并列出全部候选名。未签名打包不触发该校验，所以此前用 `FancyTool` 也能出包。

据此恢复三条约束：`Properties/DisplayName` 取第一条保留名（`妙妙小工具---串口、modbus、网络调试、图像转换、文本文件加密解密工具`，与 1.1.0.0 成功打包时一致）；清单 `Identity/Publisher` 与 `Package.StoreAssociation.xml` 的 `Publisher` 统一为 `CN=CF259542-70C0-4852-9523-066A80212473`（这些保留名正是在该 DN 名下预留的，占位 DN 会让商店侧认不出）；`Identity/Name` 与 `MainPackageIdentityName` 同为 `FancyTool.FancyTool`。

开始菜单与任务栏显示的是 `uap:VisualElements/DisplayName`（`Fancy Tool`），不受此约束影响；`Properties/DisplayName` 只出现在商店列表和「设置 - 应用」里，因此可以保持为较长的商店保留名。`PublisherDisplayName` 未列入校验范围，与 `Package.StoreAssociation.xml` 同为 `FancyTool`。

本次只做了静态校验（本机无 Visual Studio 与 DesktopBridge，无法真实打包）：清单与商店关联文件的 Identity 名、Publisher、保留名包含关系均已用脚本逐项比对通过，XML 可解析、UTF-8 BOM 与 CRLF 保持不变；真实签名打包仍需在装有 VS 的机器上跑一次确认。

## 2026-12-06 补充：恢复 VS 本地部署布局的缺件

从已注册的 Release/x64 开发包启动时，`.NET Runtime` 事件 1026 记录 `Program.Main` 加载 `Serilog.dll` 失败，同时产生 Application Error 1000（`0xe0434352`）。`vs.appxrecipe` 的 579 个负载文件均有源文件，已注册的 `AppX` 目录缺少其中 100 个，包括 Avalonia 依赖和 FFmpeg DLL。重新激活同一包时复现了异常。

打包工程在 VS 构建开发包的部署清单后，按 `AppxPackagePayload` 补齐已有 `AppX` 布局中缺失的路径。首次部署、文件更新、过期文件清理和注册仍由 VS 处理。全量重建布局也能恢复文件，但需要重新复制整个包。单独复制 `Serilog.dll` 会留下同一清单中的其他缺件。

在 Windows 11 x64（26300）、VS MSBuild 18.10.1 和 .NET SDK 11.0.100 上，从仓库根目录执行以下命令。`MSBuild.exe` 取 Visual Studio 安装目录的 `MSBuild/Current/Bin/amd64/MSBuild.exe`。验证时使用本机的 NuGet 缓存并关闭审计查询。

```powershell
MSBuild.exe FancyToolAva.Msix/FancyToolAva.Msix.wapproj -restore -m:1 `
  -p:Configuration=Release -p:Platform=x64 -p:BuildingInsideVisualStudio=true `
  -p:GenerateAppxPackageOnBuild=false -p:NuGetAudit=false

$devPackage = Get-AppxPackage -Name 'SennpaiStudio.---modbus'
Start-Process explorer.exe "shell:AppsFolder\$($devPackage.PackageFamilyName)!App"
```

原注册布局的 579 个文件均存在，重复构建未再次复制布局文件。通过同一应用 ID 连续激活三次均出现 Avalonia 主窗口，退出码均为 0。检查启动和退出期间的应用程序事件日志，未新增 1026 或 1000 事件。证据保存在 [.qa/msix-startup-2026-12-06](../../../.qa/msix-startup-2026-12-06/)，包括 `before-missing.txt`、`before-reproduced-events.json`、`after-live-ide.log`、`after-live-repeat.log` 和 `after-activation.json`。

当时在隔离目录中对照验证命令行干净打包，修复部署布局前后均在 `_GenerateAppxPackageRecipeFile` 报 `APPX0703`，清单引用的 `cli\fancy-tool.exe` 缺少对应负载。原始输出见同目录的 `pack-baseline.log` 和 `pack-fixed.log`。CLI 负载的修复和复测见 [ADR 0021](0021-cli-project-core-extraction-and-skill-install.md#2026-12-06-补充四在-sdk-收集发布输出前发布-cli)。
