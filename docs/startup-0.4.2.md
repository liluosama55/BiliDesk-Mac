# 0.4.2：减少首播等待

安装 [0.4.2 arm64 安装包](<../dist/BiliDesk-Mac-0.4.2-arm64.dmg>)，替换旧应用前退出主程序和独立播放器；账号、收藏和设置保留。仍为 macOS 13+、Apple Silicon 预览版。

## 改了什么

此前在线 DASH 必须先把完整视频和音频下载到本地，再交给 AVKit 合成。现在优先解析 MP4 的 `sidx` 索引，将原始双轨映射为只监听 `127.0.0.1` 的 HLS 播放列表；AVKit 通过字节范围按需取数据，先播放，再继续缓冲。CDN 请求仍携带原有 Referer / User-Agent，没有改为画质缩水或只播音频。

没有索引、不支持 Range 或媒体失败时自动回退兼容预载。索引解析限制为头部 64 KiB、最多 4096 段；特殊或超长源可能触发回退。本地双轨离线播放保持原有合成路径。

弹幕和 SponsorBlock 改在开播后异步加载，不作为打开播放器的前置条件；切集后的旧请求通过 BV / CID 上下文校验丢弃。自动缓存等待首帧和缓冲稳定；不可导出的 HLS 资产跳过缓存，不阻塞播放。

## 测到的结果

| 场景 | 结果 | 证据 |
| --- | --- | --- |
| 60 秒合成双轨，视频约 12.17 MB，每路限速约 256 KiB/s | 0.4.1 整体测试 49.185 秒，新版 9.635 秒；新版首帧 3.709 秒 | [旧版对照](<../artifacts/0.4.2-startup-baseline.log>)、[新版限速回归](<../artifacts/0.4.2-hls-startup-final.log>) |
| 同一限速回归的新版本 | 结束时视频仅传 1.12 MB、音频 0.30 MB；有实际解码帧及双轨，未回退预载 | 同上；不是等下载完成再显示窗口 |
| 同一真实公开视频、冷缓存、当前网络 | 开发版原生首帧约 0.761 秒；最终打包辅助播放器复测约 3.409 秒；均有视频帧与音轨，未回退 | [真实媒体结果](<../artifacts/0.4.2-hls-live-final.json>)、[打包版复测](<../artifacts/0.4.2-bundle-live.json>) |
| 服务端拒绝 Range | 经生产 HLS 适配器失败后自动转兼容预载，仍解码出视频和音轨 | [HTTP 回归](<../artifacts/0.4.2-http.log>) |
| 索引偏移、时长、初始化段、非法或截断索引 | 全部通过 | [功能回归](<../artifacts/0.4.2-parity.log>) |
| 收藏队列、完整分 P / 合集、切集、自动连播、封面侧栏 | `Failures: 0` | [导航回归](<../artifacts/0.4.2-navigation.log>) |

“整体测试用时”包含辅助进程启动、实际播放一段和退出；“首帧”从原生播放器开始加载计时，不包含用户点击前后的 API 取地址、弹窗或进程启动。两者不是同一个指标。真实媒体只是一条视频、一次网络环境下的结果，不承诺所有视频固定秒开。自动检查了视频像素、音轨和时钟，没有替代人工扬声器听音。

## 复现

在项目根目录执行，需 .NET SDK 8、Swift / Xcode Command Line Tools、Python 3，以及生成测试素材所需的 ffmpeg；交付应用不依赖 ffmpeg。

```bash
bash native/build.sh
dotnet build tests/BiliDesk.Startup -c Release
python3 native/test_startup.py --bridge tests/BiliDesk.Startup/bin/Release/net8.0/BiliDesk.Startup.dll
python3 native/test_http.py native/build/self-test.mp4 tests/BiliDesk.Startup/bin/Release/net8.0/BiliDesk.Startup.dll
dotnet run --project tests/BiliDesk.Parity -c Release -- --native --live
dotnet run --project tests/BiliDesk.Navigation -c Release -- --native --live-cover
```

HTTP 回归使用的短合成媒体生成方法见 [README 验证](<../README.md#验证>)。测试临时目录与真实账号隔离。

实现入口：[分段适配与 MP4 索引](<../src/BiliDesk.Core/Services/ProgressiveStreamServer.cs>)、[启动播放器](<../src/BiliDesk.Core/Services/PlayerService.cs>)、[认证桥接及异步附加数据](<../src/BiliDesk.Core/Services/PlaybackBridge.cs>)、[原生流式优先与兼容回退](<../native/main.swift>)、[限速测试](<../native/test_startup.py>)。
