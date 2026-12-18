# 安装与更新

[文档目录](README.md) · [下一步：揭棋接管](jieqi-takeover.md)

## 选择发布包

从 [PaddiSoft/PaddiChess Releases](https://github.com/PaddiSoft/PaddiChess/releases) 获取 Windows x64 便携包 `PaddiChess-Windows-x64*.zip`。GitHub 自动生成的 `Source code.zip` 是源码，不是可直接运行的桌面程序。

本项目当前只交付并验证 **Windows x64** 包，入口为解压目录中的 `Paddi象棋.exe`。包内自带 .NET 10 运行时、AB-JChess 揭棋引擎与 NNUE、OCR 模型，无需另装 .NET。完整解压并保留目录结构，不要只复制可执行文件。Windows 版要求 Windows 10 1903（18362）或更新系统。

> macOS 的平台桥接源码仍在仓库中，但随包揭棋引擎仅支持 Windows x64，当前界面也没有指定外部引擎的入口；macOS / Linux 不作为当前交付目标。

## 电脑版揭棋识别模型（必读）

Web16 揭棋整盘模型因体积较大**不随仓库或安装包分发**，是本机运行资产：

1. 取得 `jieqi_web16_stage2.onnx`（SHA256 `618277a3feaf9cbf8869878774c589374bc1b3047f818ca35e013bd8904e148a`）。模型来源与校验见 [模型来源](../PaddiChess/Assets/Recognition/web16/SOURCE.md)。
2. 放到安装目录的 `Assets/Recognition/web16/jieqi_web16_stage2.onnx`。
3. 连接时会校验文件存在与哈希；缺失或不匹配会明确报错，不会静默回退到其他模型。

覆盖解压新版本不会删除你已放置的模型，正常更新无须重复拷贝。

## 首次启动与权限

1. 完整解压 ZIP 到可写目录，双击 `Paddi象棋.exe`。
2. 顶部若出现权限提示，按页面按钮在系统设置中为 `Paddi象棋` 开启**屏幕录制**与**辅助功能/输入**权限；返回应用会自动重新检测。权限检查只查询状态，不会修改系统安全设置。
3. 在"目标"下拉刷新并选择揭棋窗口，按[揭棋接管](jieqi-takeover.md)的连接步骤操作。

目标窗口需要保持可见、未最小化。显示缩放、DPI、显示器或窗口尺寸变化后请重新定位。捕获与输入受目标绘制方式、进程权限和桌面状态影响；Windows 上若目标以管理员身份运行而客户端不是同等权限，输入可能被拒绝。

## 更新、备份与卸载

- 更新前停止接管并关闭应用，再替换整个发布目录；你的设置与历史位于用户数据目录，不在发布包中。
- 偏好、会话、事件日志和失败样本的位置与内容见[数据与隐私](privacy-and-data.md)，建议连同手动备份一起保留。
- 旧 `PikaDesk` 目录会在正常设置加载时把缺失文件复制到新的 `Paddi象棋` 目录，不覆盖新文件、不删除旧目录。
- 删除程序目录只移除程序；要清除数据需另行处理用户数据目录。

## 第三方许可文件

Windows 便携包的依赖许可位于 `Licenses`；揭棋引擎、NNUE、OCR 模型分别保留来源、许可与 SHA-256 说明，见 `Engine/AB-JChess/`、`Assets/Ocr/SOURCE.md` 与 `Assets/Recognition/web16/SOURCE.md`。
