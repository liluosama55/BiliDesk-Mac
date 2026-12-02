# BiliDesk Mac 0.1.0 验证记录

验证日期：2026-10-19。测试机：arm64，`sw_vers -productVersion` 返回 27.0.1。应用最低目标为 macOS 13，未在所有旧版 macOS 上回归。上游基线：`717a9878da9cc975c8756659e854d8d424ccee49`。

## 结果

| 检查 | 结果 | 证据与边界 |
| --- | --- | --- |
| C# Release 构建 | 通过 | 首次有 UnixFileMode 平台分析警告；应用调用点已加平台保护，最终打包成功 |
| 自包含 arm64 发布 | 通过 | 自带 .NET 运行时，启动无需系统 dotnet |
| 会话隔离、保存读取、0600 权限、退出 | 4 项通过 | 合成测试会话，测试目录结束后删除 |
| 热门、搜索、二维码、详情、播放 URL | 5 项通过 | 热门与搜索各返回 20 条；播放档位 64，单流 |
| 真实视频播放自检 | 通过 | 视频轨道 1、音轨 1、成功获取解码帧、播放时间推进超过 0.75 秒 |
| HTTP 单流与双流自检 | 通过 | 本地 H.264/AAC 素材；同时验证 Referer、User-Agent；单流还验证 Range 请求 |
| 应用包启动 | 通过 | 直接启动包内入口及 LaunchServices `open -n -W` 均退出 0，截图有真实首页数据 |
| 签名结构 | 通过 | `codesign --verify --deep --strict`；仅 ad-hoc，不等于 Apple 公证 |
| DMG 完整性 | 通过 | `hdiutil verify` 返回校验有效 |
| 手机扫码确认 | 待人工验收 | 测试仅生成二维码，不代替本人确认登录 |
| 登录后推荐、历史、收藏、稍后再看 | 待人工验收 | 界面与接口已接入，未用真实用户会话验证 |
| 音频硬件输出 | 待人工验收 | 自检明确返回 `audioOutputVerified:false`，未录制扬声器或做听音验收 |
| Intel、macOS 13–26 | 未测 | 不宣称跨架构或所有系统版本已验证 |

## 可复现入口

构建与测试命令见 [README](<../README.md>)。主要证据：

- [接口与会话测试输出](<../artifacts/smoke-results.json>)：9 项检查，失败数 0；文件头包含编译器警告，因此是原始日志而非纯 JSON。
- [HTTP 播放测试](<../native/build/http-test-results.json>)：单流、双流返回成功，记录测试请求头。
- [交付播放器真实视频自检](<../artifacts/bundled-player-result.json>)：轨道、解码帧及时间推进结果。
- [打包日志](<../artifacts/package-build.log>)：发布、签名、plist 与 DMG 构建。
- [LaunchServices 启动截图](<../artifacts/mac-finder-home.png>)：最终应用包的界面检查。

## 实现结论与下一步

原项目 Windows UI 依赖由 Avalonia 界面替代；C# HTTP/模型/会话层移植到 net8.0；Swift AVKit 代替 Windows 播放器。证据支持“可在本机启动、浏览、搜索并解码真实视频的 Mac 预览版”，不支持“原版全功能完全迁移”的表述。

下一步人工验收：安装后搜索一个短视频，确认画面与声音同步，测试暂停/跳转；手机扫码并确认账号名；刷新历史、收藏与稍后再看。随后再补收藏分页、DASH 边下边播、弹幕和互动功能。

## 打包修正记录

首次把全部 .NET 文件放在 Contents/MacOS 时，codesign 将托管 DLL 视为嵌套代码，报 `code object is not signed at all`。最终将运行时与托管程序集放入 Contents/Resources/bin，先单独签 Mach-O 文件，再通过 Contents/MacOS 的启动器进入程序；签名及 LaunchServices 启动均已复验。

源码包不包含 SDK、NuGet 缓存、用户会话、短期有效播放 URL 或媒体素材；包含复现脚本、项目版本声明、许可证和选定验证记录。
