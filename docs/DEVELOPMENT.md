# 开发与发布检查

使用仓库 `global.json` 固定的 SDK 和 PowerShell 7。`build.ps1` 执行锁定还原、Release 回归、许可归档验证、自包含发布、发布 EXE 转换和安装包编译。正常构建使用官方 NuGet；本地工具缓存不是源码包的一部分。

## 项目架构

仓库采用三层模块化结构：

- `src/Cad2Nc.Core`：纯领域与几何内核，包含 DWG/DXF 导入清理与容错隔离、标准母板/内孔识别、刀路规划器与 `INcPostProcessor` 后处理器（宝元 LNC / 通用 Fanuc）。
- `src/Cad2Nc.Application`：应用会话与状态层，包含会话协作器、配置/任务持久化（`settings.json` 与 v3 任务/配置格式）、ViewModel（MVVM）与热敏标签渲染数据。
- `src/Cad2Nc.App`：WinUI 3 桌面壳层，按模块化 View（`TitleBarView`、`SimpleDockView`、`ContourPanelView`、`ParameterPanelView`、`ResultsDrawerView`、`SettingsPageView`、`GuidePageView`、`ToastNotificationView`）与终末地主题令牌/控件模板组织。
- `src/Cad2Nc.Cli`：无界面命令行转换入口，与 GUI 共用核心规划与后处理逻辑。

生成时由 MachiningCoordinator 为每块板创建 NcProgramResult。该对象关联计划、预览文本、机床文本和各自的运动行号。回放、复制、批量写出复用这份结果。读取外部程序时，解析与预览共用按偏移定位的 NcSourceLines。

WorkbenchSession 的文档、编辑、生成流程分别放在 Session 下的分部类中。参数草稿由 ParameterEditorViewModel 管理，筛选由 ContourListViewModel 管理。每次状态提交后统一更新相关绑定，平移缩放和回放逐帧变化单独处理。

## 版本规则

`Directory.Build.props` 中的 `Version` 是唯一版本来源。同一轮功能和修复可以分多次提交。全部工作收齐后统一更新一次版本号、变更记录和示例，按同一版本复跑发布检查。任务和设置的 schema 版本独立于应用版本。

当前发布工具只接受三段非负整数的稳定版本，每段范围为 `0–65534`，不允许多余前导零；暂不支持 `-beta` 等预发布后缀或构建元数据。`AssemblyVersion`、`FileVersion` 和 Windows 应用清单自动派生为 `$(Version).0`；应用清单从模板在构建时生成，不再手动维护版本字段。安装器、CLI 摘要、示例和发布检查均读取同一版本。

## GitHub 自动检查与发布

Windows 工作流在 push、pull request 和手动触发时运行构建与依赖审计。分支验证另将同一 x64 安装包交给 Windows Server 2022 和 Windows 11 ARM 托管机，检查实际安装、升级、WinUI 和卸载。Windows 11 ARM 使用 x64 仿真。测试附件临时保留一天。构建和审计只有 `contents: read` 权限。建议将两个作业都设为合并前必需检查；测试报告会保存在 Actions 的构建产物中。

推送 `v主版本.次版本.修订号` tag 时，两个作业全部通过后，额外的发布作业自动创建 GitHub Release，提供 Windows x64 安装 EXE、对应源码 ZIP 及两份 SHA-256 校验文件。发布作业单独使用 `contents: write` 和 GitHub 自动提供的 `GITHUB_TOKEN`，无需额外配置个人访问令牌；分支 push、pull request 和手动检查不会发布。

tag 必须与 `Directory.Build.props` 中的 `Version` 完全对应。[CHANGELOG.md](../CHANGELOG.md) 按版本倒序记录变更，标题格式为 `## 3.0.0`。安装包附带完整更新记录，GitHub Release 使用对应版本的条目。

1. 修改唯一的 `Version`，在 `CHANGELOG.md` 顶部添加新版本的条目，更新当前示例和需要同步的文档。
2. 运行 `./build.ps1`、`./scripts/generate_example.ps1 -VerifyOnly`、`./scripts/test_release_workflow.ps1` 和 `./scripts/audit_dependencies.ps1`，确认构建与检查通过。
3. 提交并推送改动，确认该提交的远端构建与审计通过，再给同一提交创建并推送 tag：

```powershell
$version = ([xml](Get-Content Directory.Build.props -Raw)).Project.PropertyGroup.Version
git tag -a "v$version" -m "CAD2NC $version"
git push origin "v$version"
```

4. tag 工作流完成后，在 GitHub Release 核对版本、更新说明、安装 EXE、源码 ZIP 及两份 SHA-256 校验文件。

版本不匹配、测试失败、审计不可用、安装包或源码校验失败都会阻止发布。公开前会再次核对远端 tag 仍指向本次验证的提交，避免测试后 tag 被移动而发布错误内容。上传先写草稿，全部附件上传成功才公开；失败后可在 Actions 重跑以继续同一草稿。`./scripts/test_release_workflow.ps1` 使用模拟 GitHub CLI 检查失败处理，不会创建真实 Release。

已发布版本保持固定：不移动或重建 tag，不替换公开 Release 的附件；需要修正时递增版本并发布新 tag。发布脚本遇到已公开的 Release 会保留原下载文件。这是仓库发布约定与脚本保护，不代表已启用 GitHub 服务端的 tag 保护或不可变 Release 设置。

独立审计命令：

```powershell
./scripts/audit_dependencies.ps1
```

审计使用显式官方数据源，覆盖直接和传递依赖、所有严重级别；NU1900–NU1905 全部视为错误。服务不可用也失败，不会报告“无漏洞”，不会自动升级依赖。普通构建关闭内联审计以与该作业分开；构建成功不能代替审计成功。机制见 [NuGet 官方审计说明](https://learn.microsoft.com/en-us/nuget/concepts/auditing-packages)。

## 性能与机床输出回归

在仓库根目录完成锁定还原后，用独立的 PowerShell 会话运行下列命令。固定分层编译选项便于同机对比。

```powershell
$env:DOTNET_TieredCompilation = '0'
dotnet run --project tests/Cad2Nc.Benchmarks -c Release --no-restore
```

程序以固定合成样本测量导入、已载入文档与列表同步、单次编辑、视口更新、稳定起刀、回放校验与外部 NC 解析。每项先预热，输出时间中位数及当前线程分配量。耗时仅供同机比较。Windows CI 会检查列表和选择更新次数，并在输出哈希与 2.9.1 对照文件不一致时停止发布。验收方法与测量范围见 [验证记录](VALIDATION.md)。

## Windows 签名与验收

启用 Smart App Control 的电脑可能拦截没有可信签名或信誉记录的新二进制文件。需要签名时，先由发布者向受信任的机构取得代码签名证书，确保 Windows 当前用户的个人证书存储区可以访问私钥。仅在受控的发布机器上签名，核对提交、依赖清单和签名者身份。仓库不接收私钥或 PFX。

```powershell
# 查看可选代码签名证书。选择经授权的发布者，将其指纹放入进程环境变量。
Get-ChildItem Cert:\CurrentUser\My -CodeSigningCert | Select-Object Subject, Thumbprint, NotAfter
dotnet restore CAD2NC.slnx --locked-mode
./scripts/test_installer_modes.ps1 -CodeSigningThumbprint $env:CAD2NC_SIGNING_THUMBPRINT
./build.ps1 -PortableZip -CodeSigningThumbprint $env:CAD2NC_SIGNING_THUMBPRINT
$version = (./scripts/release_metadata.ps1).Version
./scripts/verify_signatures.ps1 -InstallerPath "dist/CAD2NC-Setup-$version-x64.exe" -RequireTrusted
```

指纹只用于选择证书。脚本检查当前信任链、代码签名用途和私钥，拒绝缺失或自签名证书。发布程序在 EXE 自检前签名。构建只给项目四个二进制文件以及已审核的 ACadSharp、NetTopologySuite、QRCoder 中未签名的文件签名，保留供应商的有效签名。发现未知未签名文件或无效签名时中止。签名和时间戳摘要使用 SHA-256，时间戳服务为 [DigiCert RFC 3161](https://knowledge.digicert.com/general-information/rfc3161-compliant-time-stamp-authority-server)。Inno Setup 在编译期调用同一证书签署安装器、临时副本和卸载程序。最后写入校验文件。

未指定证书时保持无签名构建。普通 CI 无发布者私钥。运行 ./scripts/verify_signatures.ps1 可只读检查安装载荷，不使用 -RequireTrusted 时仅报告问题。./scripts/test_signing.ps1 生成一次性证书测试空白安装器的签名接口，验证该证书不受信任，随后删除样本和密钥。该测试不会安装程序，也不会向系统证书存储区添加信任。

受信任的本地证书链仍需对照 [Microsoft 发布者要求](https://learn.microsoft.com/en-us/windows/apps/develop/smart-app-control/code-signing-for-smart-app-control) 核实。签名后还要在启用 Smart App Control 的目标系统验证安装、启动、转换和卸载。详见 [Inno Setup 签名说明](https://jrsoftware.org/inno-setup/documentation/topic_setup_signtool.htm)。

## 文档截图刷新

在交互式 Windows 桌面终端运行 `./scripts/capture_doc_screenshots.ps1`，会自动以隔离临时配置（不含个人路径）和公开合成图纸启动 `dist/CAD2NC/CAD2NC.exe`，依次刷新 `docs/images/` 下的简单模式、高级模式（明/暗）、窄屏、设置页、旧结果待更新和 NC 阅读器截图。

同一终端运行 `./scripts/capture_doc_screenshots.ps1 -CheckWorkbench -RequireAllWidths` 可检查实际输入、双板导出确认与取消、标签预览、六个窗口断点及程序切换。测试读取实际客户区尺寸，桌面不够宽时会报错。可用 `-Executable` 指定本次构建的程序。运行需要交互式桌面和允许执行该构建的系统策略。

## 许可及源码包

还原后可单独运行 `./scripts/verify_licenses.ps1`。它核对 App 还原资产中的全部包及下载依赖、逐版本许可与元数据、字节数和 SHA-256。许可归档保持原始字节，不做 Git 换行转换。

构建和发布校验共用 `scripts/release_source_files.ps1`；源码包包含仓库配置、CI、全部文档和公开示例，排除编译缓存及本地用户文件。源码 ZIP、安装包以及可选便携 ZIP 均生成 SHA-256 文件。发行时将安装包、源码 ZIP 和校验文件放到 GitHub Releases；不要提交 dist 目录。

分支构建还会解压同一份便携包，在隔离的用户配置下运行以下两项高级模式检查。两个脚本均只操作自己启动的窗口，结果保存在 build 目录下各自的测试文件夹中。

```powershell
./scripts/test_header_layout.ps1
./scripts/test_workbench_storage.ps1 -NativePickers
```

两项检查使用 ACadSharp 写出的 workbench_mm.dxf，含 1220×2745 mm 母板和 348×900 mm 零件，匹配默认母板原点。布局检查会切换应用明暗主题并测量实际客户区、侧栏和结果区。存储检查验证中文文件名、任务重开、同名覆盖、另存为和目录设置。未指定 -NativePickers 时仅验证系统选择器的打开与取消，跳过填写和提交。测试要求独立交互式桌面，建议在一次性 Windows 虚拟机中运行。

## 历史 UI 验证工具

`test_workbench_v23.ps1` 和 `test_workbench_playback.ps1` 是 2.5 工作台的历史工具，断言包含旧控件、播放文字和工艺配置，不是当前版本验收套件。需要图纸的模式须显式传入 `-Drawing`，不会读取作者电脑的默认路径。播放脚本要求 4 个轮廓，其中 3 个加工轮廓和 1 个母板；综合脚本需要足够轮廓以检查多选等交互。原私有验收图纸未随仓库提供。

`test_workbench_v23.ps1 -Part NcPreview` 无需 `-Drawing`。历史脚本只能在匹配版本及输入下使用，截图和人工操作结果须另外记录；不能以核心测试通过声称这些 UI 脚本也已通过。
