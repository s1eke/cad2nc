# CAD2NC 安装器

当前构建版本为 CAD2NC 3.0.0，标准产物为 `dist/CAD2NC-Setup-3.0.0-x64.exe`。版本唯一来源为 `Directory.Build.props` 中的 `Version`，安装器、程序集和构建时生成的应用清单均从它派生，构建时检查发布载荷版本一致。发布规则与 tag 自动发布见 [开发与发布检查](../docs/DEVELOPMENT.md)。

安装器使用未修改的 Inno Setup 7.1.0 x64。编译器与内置简体中文语言文件来自官方版本，不包含在 CAD2NC 运行目录中。完整 Inno Setup 许可随 CAD2NC 安装在 `licenses/InnoSetup-LICENSE.txt`。

- 官方版本：https://github.com/jrsoftware/issrc/releases/tag/is-7_1_0
- 下载：https://github.com/jrsoftware/issrc/releases/download/is-7_1_0/innosetup-7.1.0-x64.exe
- SHA-256：`0362a383ed217d4c4239b5933866dd96d3eb2102737da92f80f6057a4b40df2f`
- 验证依据：2026-09-04 官方不可变 GitHub release 的 asset digest，下载文件具有有效的 `Pyrsys B.V.` Authenticode 签名。
- 官方验证方法：https://jrsoftware.org/isdl-verify.php
- 原始许可：https://raw.githubusercontent.com/jrsoftware/issrc/is-7_1_0/license.txt
- 编译器便携安装逻辑：https://github.com/jrsoftware/issrc/blob/is-7_1_0/isportable.iss

`AppId=CAD2NC` 是持续升级标识，不随版本变化。GUI 持有的 `Local\CAD2NC.Gui.InstallLock` 与 `AppMutex` 对应：安装/卸载遇到应用运行时要求用户保存并退出，不强制结束进程。安装器保持当前用户权限；应用清单保留 `asInvoker`，桌面拖入图纸时不需要管理员权限。

应用在首次写入相应目录时创建 Windows 实际「文档」下的 `CAD2NC\任务` 或 `CAD2NC\NC`，安装器不预建或搬移用户输出目录。应用允许分别修改默认目录并立即持久化，升级保留现有设置，卸载保留用户任务、NC 和设置。另存为最终后缀与覆盖确认、二维 NC 播放控制及限制见 [使用说明](../docs/PORTABLE.md)。

工作台默认进入三步引导的简单模式，支持随时在右下角或设置页切换至完整三栏高级模式，并保留中央结果抽屉（默认占中央区域 23%）和 NC 源码并排阅读布局，界面操作名称为「保存任务」与「导出 NC」。安装器不重置用户设置（`%LOCALAPPDATA%\CAD2NC\settings.json`）：工作模式、主题偏好及已有合法 CAD 侧栏宽度继续沿用，应用缺省为左 240、右 320 DIP；独立 NC 详情宽度缺省为 480 DIP，仅保存到本机设置。新任务及参数文件为版本 3，兼容读取版本 1/2；缺少稳定顺序字段时迁移为开启，保存后才更新文件格式。缺少启动默认字段时，应用采用宝元 LNC 内置配置；用户可明确保存启动默认。当前构建与安装的实际验收范围见 [验证记录](../docs/VALIDATION.md)。

同一个离线安装包自动识别以下场景，欢迎页、确认页、操作按钮、进度页和完成页使用对应说明：

| 电脑上的状态 | 操作 |
| --- | --- |
| 未安装 | 安装 CAD2NC，可选择程序位置和桌面图标。 |
| 旧版本 | 更新 CAD2NC，显示当前版本和更新后的版本。 |
| 相同版本 | 重新安装此版本，用于补齐或恢复程序文件。 |
| 已有安装记录，版本无法读取 | 允许重新安装并补齐程序文件，明确保留任务和设置。 |
| 比安装包更新的版本 | 拒绝覆盖；提示使用相同或更新版本的安装包。静默运行也会拒绝。 |

检测只读取当前用户 64 位视图中的 `CAD2NC_is1` 卸载项，不搜索其他用户或搬移便携版。优先使用合法的 `DisplayVersion`；缺失或异常时依次读取原目录中 `CAD2NC.exe`、`CAD2NC.dll` 的二进制版本。版本按最多四段数字比较，缺少末尾段视为零。缺少 EXE 或目录不会把已有安装误判为首次安装；只在确定原版本更高时拒绝覆盖。安装前再核对一次版本，防止静默流程绕过判断。

更新和重新安装沿用程序位置，不重复显示目录和快捷方式选择页。`UsePreviousTasks` 与 `UsePreviousGroup` 沿用上次安装时的快捷方式选项；用户手动删除的原快捷方式可能按该选项恢复，因此不承诺保留手动修改后的图标状态。

常规构建不携带发布者私钥。编译器的签名只证明编译器的来源。具备受信任代码签名证书的发布者可按 [签名与验收](../docs/DEVELOPMENT.md#Windows-签名与验收) 同时签署程序文件、安装器、临时副本和卸载程序。

`scripts/test_installer_modes.ps1` 提取生产脚本中的纯版本判断函数，使用固定 Inno 编译器执行 38 项合成数据断言，包括更新、同版重装、四段版本、数值排序、降级、异常注册版本以及 EXE / DLL 回退。测试程序没有安装载荷、快捷方式或卸载项，初始化中写入工作区结果后固定返回 `False`，不会执行产品安装或修改用户注册表；临时产物保留在 `build/installer-modes-*`。

`scripts/test_installer.ps1 -InstallerPath <安装包> -StaticOnly` 校验产物哈希、版本以及安装脚本的权限、运行锁、用户数据保护和离线模式约束。动态模式检查当前 Windows 身份、HKCU 实际 SID 和用户目录，遇到已有安装时拒绝执行。默认仅支持有独立注册表的 CodexSandboxOnline/Offline 测试账户。指定 -HostedRunner 时还要求 GitHub 托管的一次性 Windows 虚拟机及对应工作区。首次安装和重装使用 /NOICONS。指定 -CheckUpgrade 时会校验并安装固定的 2.9.1 发布包，测试升级、拒绝降级、用户文件保留和最终卸载。仅在一次性托管虚拟机中启用快捷方式的创建和保留检查。卸载程序必须与本次安装目录和 Windows 登记的文件完全匹配。
