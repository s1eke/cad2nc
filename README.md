# CAD2NC

中文 Windows 数控开料加工工作台（C# / .NET 10 / WinUI 3）。读取 DWG / DXF，自动识别标准母板与零件内孔，实时预览成品边、刀心轨迹与二维回放，导出宝元 LNC 或通用 Fanuc NC 程序及母板热敏标签；同时支持只读打开已有 NC 文件查看源码与二维轨迹。

![CAD2NC 简单模式工作台](docs/images/workbench-simple.png)

> 更多界面截图：[高级模式（浅色）](docs/images/workbench-single-page.png) · [高级模式（深色 + NC 代码）](docs/images/workbench-dark.png) · [只读 NC 并排阅读](docs/images/nc-reader.png) · [旧结果待更新](docs/images/stale-result.png) · [窄屏布局](docs/images/workbench-compact.png) · [设置页](docs/images/settings-page.png)

## 核心特性（3.0.0）

- **简单与高级工作台**共用图纸和加工状态。先核对参与加工数量、筛选范围和目标 Z，再生成刀路。修改后可查看结果失效原因，批量操作可一步撤销。
- **终末地工业风格界面与双主题**：浅色纸面与深色碳黑双主题即时切换，顶部浮动 Toast 通知不挤压画布，支持自适应视口缩放与底部图例层开关。
- **高鲁棒性 CAD 导入与自动识别**：原生读取 DWG / DXF，大坐标端点自动缝合与微毛刺过滤、重合边去重、按连通分量隔离局部异常；自动识别 `1220×2440`、`1220×2745`、`1220×2800`、`1830×2440`、`1220×1830` 等标准母板，以及零件内部圆孔、矩形孔和拱形开口（自动设为内侧加工）。
- **稳定优先加工与多母板导出**：支持宝元 LNC（板底 Z0、斜坡下刀、留皮/分层策略、停车点与 M17）与通用 Fanuc 配置，按母板分组生成独立程序，导出前可核对目标文件和覆盖情况。支持 60×40 mm 热敏分拣标签打印。
- **二维 NC 模拟回放与外部 NC 阅读**：生成后可按 `0.25×`–`10×` 倍率预览空移与切削运动，也可直接打开外部 `.nc` 并排查看源码、编码、参数来源与二维轨迹。点击代码行定位运动，或用「适应切削区」查看加工范围。

## 安装与使用

支持 Windows 10 22H2 和 Windows 11 x64。下载并运行对应版本的离线安装包，向导会自动识别已有版本并提供首次安装、更新或重新安装选项。[下载安装包](https://github.com/s1eke/cad2nc/releases) · [安装说明](docs/INSTALL.md)

1. 打开或拖入一份 DWG / DXF（或打开已保存的 `.cad2nc.json` 任务）。
2. 在右侧引导栏核对图纸轮廓（零件内孔自动设为内侧、母板默认不加工）及板厚、切深、留皮、刀径等核心参数，点击「生成刀路」。
3. 在画布中预览成品边、刀心路线与二维模拟回放，点击「导出 NC」或「打印标签」。多母板图纸点击「查看导出清单」逐项核对并确认。需要稍后继续调整时，使用「保存任务」。

[使用说明](docs/PORTABLE.md) · [更新记录](CHANGELOG.md) · [示例与复现](examples/README.md)

## 从源码构建

项目采用三层模块化架构（`Cad2Nc.Core` / `Cad2Nc.Application` / `Cad2Nc.App` WinUI 3 MVVM），构建需要 Windows x64、PowerShell 7 和 [global.json](global.json) 指定的 .NET SDK：

```powershell
./scripts/prepare_inno.ps1
./build.ps1
```

安装包、SHA-256 校验文件和对应源码 ZIP 输出至 `dist/`。详情见 [开发与发布](docs/DEVELOPMENT.md) · [示例与复现](examples/README.md) · [验证记录](docs/VALIDATION.md)。

项目采用 [GPL v3](LICENSE)。第三方依赖许可见 [第三方声明](docs/THIRD_PARTY_V2.md)。
