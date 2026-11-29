# CAD2NC

中文 Windows 加工工作台。读取 DWG / DXF，识别内孔和母板，预览刀路并导出宝元 LNC 或通用 Fanuc NC。也可打开已有 NC 查看源码和二维轨迹。

## 安装与使用

支持 Windows 10 22H2 和 Windows 11 x64。下载并运行对应版本的安装包。安装向导会识别已有版本并提供更新选项。[下载安装包](https://github.com/s1eke/cad2nc/releases) · [安装说明](docs/INSTALL.md)

1. 打开或拖入一份 DWG / DXF。
2. 核对加工轮廓、刀具和原点，点击「生成刀路」。明确位于零件内部的闭合开口会自动设为内孔。
3. 预览成品边和刀心路线，点击「导出 NC」。多母板图纸可按板导出。需要稍后继续调整时，使用「保存任务」。

[使用说明](docs/PORTABLE.md) · [工作台截图](docs/images/workbench-single-page.png) · [更新记录](CHANGELOG.md)

## 从源码构建

项目使用 C#、.NET 和 WinUI 3。构建需要 Windows x64、PowerShell 7 和 [global.json](global.json) 指定的 .NET SDK。

```powershell
./scripts/prepare_inno.ps1
./build.ps1
```

安装包、SHA-256 校验文件和对应源码 ZIP 位于 `dist`。[开发与发布](docs/DEVELOPMENT.md) · [示例](examples/README.md) · [验证记录](docs/VALIDATION.md)

项目采用 [GPL v3](LICENSE)。依赖许可见 [第三方声明](docs/THIRD_PARTY_V2.md)。
