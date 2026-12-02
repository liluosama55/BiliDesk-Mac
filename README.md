# BiliDesk for Mac

> **致谢与来源声明**：本项目是基于原作者 **[ABING1111（B 站：_ABing_）](https://github.com/ABING1111)** 开源项目 **[ABING1111/BiliDesk](https://github.com/ABING1111/BiliDesk)** 的非官方 macOS 移植版，沿用 **GNU GPL v3.0** 协议开源。核心业务层源自上游项目，界面采用 Avalonia，播放器采用 macOS 原生 Swift / AVKit 重写。

**v1.0.0 正式版 · Apple Silicon · macOS 13+。** 安装包自带 .NET 8 运行时，采用本地 ad-hoc 签名（未做 Apple Developer ID 公证）。

👉 **[前往 Releases 下载 BiliDesk-Mac-1.0.0-arm64.dmg](https://github.com/liluosama55/BiliDesk-Mac/releases/latest)**

## 原作者主页与展示视频

- **原作者 GitHub**：[ABING1111/BiliDesk](https://github.com/ABING1111/BiliDesk)
- **原作者 B 站主页**：[_ABing_（space.bilibili.com/697238372）](https://space.bilibili.com/697238372)
- **BiliDesk 展示视频**：
  - [轻量重构，流畅进化（BV18V4w6xEhW）](https://www.bilibili.com/video/BV18V4w6xEhW/)
  - [纯净，是底色；通透，是这次的新装（BV1LNHx6HE46）](https://www.bilibili.com/video/BV1LNHx6HE46/)
  - [BiliDesk v1.0.0—纯净、小巧、开源的第三方B站（BV1GHhd6sEAj）](https://www.bilibili.com/video/BV1GHhd6sEAj/)
  - [BiliDesk · 简约至上的 B 站桌面客户端（BV1wzeh62Edu）](https://www.bilibili.com/video/BV1wzeh62Edu/)

## v1.0.0 正式版亮点

- **原生 AVKit 播放器稳定性修复**：恢复 `AVPlayer` 自适应缓冲与音频时钟等待，新增 `AVPlayerItemPlaybackStalled` 恢复兜底，修复续播 `seek` 及蓝牙耳机冷唤醒时的假死问题，并保护断点续播进度不被误覆写。
- **视频章节跳转**：自动解析视频分段章节（`view_points`），底栏实时显示当前章节并支持菜单一键跳转。
- **进度条悬停雪碧图预览**：鼠标悬停播放器进度条区域时自动浮出对应时刻画面缩略图、时间与所属章节。
- **搜索与列表增强**：视频搜索新增「综合排序 / 最新发布」切换，并补全 HTML 风控页与 `-352 / -403` 降级重试链；历史卡片展示封面观看进度条、`已看 / 总长` 角标及人性化观看时间。
- **互动与直播增强**：支持删除自己发布的评论（主程序详情页与播放器评论抽屉均带二次确认）；评论解析兼容浮点/字符串字段防崩溃；「直播」页置顶关注正在开播的主播；支持直播间发弹幕（20 字校验）；多 P 视频默认开启自动连播并优先切下一分 P；本地流代理支持主备 CDN 故障切换。

## 安装与开始使用

1. 退出旧版主窗口和独立播放器。
2. 从源码构建或打开 `BiliDesk-Mac-1.0.0-arm64.dmg`，将 `BiliDesk Mac.app` 拖入 Applications，替换旧版（原有账号与配置保留）。
3. 在访达启动应用。首次启动遇到开发者提示，可在“系统设置 → 隐私与安全性”选择“仍要打开”，保持系统整体防护开启。
4. 首页浏览热门，输入关键词、BV 号、视频链接或 B 站短链搜索。搜索类型支持视频、直播、番剧与观看历史。
5. 左下角扫码登录，或选择“官方网页登录 / 补全会话”；网页密码和验证码由 B 站官方页面处理。

## 0.4.2 首播提速

- DASH 音视频改为按 MP4 分段索引生成本机 HLS，AVKit 只读首屏需要的字节范围，不再默认下载完整双轨才播放；CDN 请求保留 Referer / User-Agent。
- 没有分段索引或线路不支持 Range 时自动尝试兼容预载；不影响本地离线播放、选集和切画质。
- 弹幕与跳过片段数据改为开播后异步挂载；自动视频缓存等待首帧及缓冲稳定，不再和首屏争带宽。

限速对照、公开视频实测和复现方法见 [首播提速记录](<docs/startup-0.4.2.md>)。以下弹幕与按钮修复继续保留。

## 0.4.1 修复

- 弹幕从原先约 10 Hz 的状态轮询中独立，按屏幕最高刷新率设置 30–120 Hz 计时器；缓存 Retina 字形位图，由独立图层移动，避免每帧重画文字与残影。
- 使用实心 sRGB 字色、轻阴影和单次透明度，不再叠加百分比描边；不同方向与固定弹幕共用物理轨道，避免互相压字。
- 详情页操作按钮统一高度、内边距、间距和垂直对齐，换行时仍保持整齐。

验证与边界见 [弹幕修复记录](<docs/danmaku-fix-0.4.1.md>)。

## 0.4 系列功能

| 入口 | 可以做什么 |
| --- | --- |
| 探索侧栏 | 排行榜、30 个分区、直播、番剧 / 追番、动态、关注 UP、我的资料、私信 |
| 热搜 / 记录 | 热搜、最近搜索、单项移除和清空；本地保存最近 20 条 |
| 视频详情 / 评论 | 简介、分享、相关推荐、点赞、投币、选择收藏夹、关注、稍后再看、评论与楼中楼 |
| 历史 / 收藏 / 稍后再看 | 分页浏览、勾选本页批量移除；历史及稍后再看支持确认后清空 |
| 下载与离线 | BV 号读取分 P、并发下载、取消 / 重试、选择目录、离线播放、移除记录但保留文件 |
| 播放菜单 | 切画质并保留进度、倍速、单集 / 循环 / 顺序播放、置顶、详情互动 |
| 弹幕 | 滚动、逆向、顶部、底部；类型、彩色、关键词 / 正则、刷屏过滤，以及区域 / 速度 / 字号 / 透明度 |
| 断点续播 | 本地保存进度，切集 / 暂停 / 关闭时上报；可关闭云历史同步 |
| 设置 | 跟随系统 / 明暗主题、强调色、80–150% 界面缩放、减少渐入动画、默认画质、CDN、缓存与诊断 |
| macOS 菜单栏 | 关闭主窗口时常驻、重新显示、退出应用 |
| 更新 | 启动检查 / 手动检查、稳定 / 预览渠道、自选 GitHub 发布仓库，只识别匹配架构的 Mac 安装包 |

动态的新投稿标记按账号与 UP 在本地建立基准，首次浏览不标成未读；查看 UP 空间后标记已阅。SponsorBlock 默认关闭，开启前设置页说明第三方请求；网络失败继续正常播放。

完整实现位置、验证结果和账号待验收项见 [上游功能对照](<docs/upstream-parity.md>)。

## 播放与列表

点击封面播放。视频右边缘小箭头展开 / 收起右侧封面选集栏；支持收藏队列、分 P、UP 合集，搜索完整列表并切换条目。收藏页“一键顺序播放”会跨页读取，先播完当前稿件全部分 P，再播放下一条收藏。选集 IPC 与连播需要保持主应用运行，可收进菜单栏。

快捷键：空格播放 / 暂停，左右方向键跳转 5 秒，上下方向键音量，F 全屏，Esc 退出全屏，Cmd+Q 退出播放器。双击画面也可全屏；画中画使用 AVKit 原生按钮，受当前流能力限制。

- 默认画质与音量会持久保存，高画质取决于账号权限、实际源及 AVKit 编码支持。
- 单流直接播放；有 MP4 分段索引的在线 DASH 默认边下边播，经过仅监听本机且带随机路径能力令牌的 HLS 适配器。索引缺失、过大、网络或格式失败时自动回退兼容预载；预载每流上限 2 GiB、最长 10 分钟，可切线路或较低画质。
- 默认尝试缓存 3 分钟以内的视频，按 BV / CID / 实际画质隔离，导出可复用 MP4；首帧及缓冲稳定后才开始，HLS 等不可导出资产跳过缓存，不阻塞播放。预算 1 GiB、单个最大 512 MiB，写入时清理 7 天未使用的文件；正在使用的缓存持有文件锁，自动清理跳过它。
- 手动下载与自动缓存分开。DASH 手动下载保存原始双轨，由内置播放器离线合成，当前不导出供其他播放器直接使用的合流单文件。
- 普通弹幕已实现；高级代码 / BAS 弹幕不渲染。Windows DWM 云母 / 亚克力效果与 Win32 内存修剪不直接移植。

之前的说明：[右侧封面栏](<docs/sidebar-0.3.0.md>)、[完整列表](<docs/full-list-0.2.1.md>)、[选集连播](<docs/navigation-0.2.0.md>)、[编码兼容修复](<docs/playback-fix-0.1.1.md>)。

## 更新与账号边界

更新检查只读取 GitHub 发布记录，由用户打开发布页安装，不自动运行安装器。本移植尚未建立独立公开发布仓库；默认上游没有 Mac 附件时会显示没有可用 Mac 更新，而不会下载 Windows 安装器。更换发布源请在设置中填写 `owner/repo`。

真实账号的投币、发评论、发送私信、关注、删除等没有自动代用户执行。扫码确认、官方网页登录、会员 / 地区权限、云历史上报和这些写操作需登录后逐项验收。测试中的账号和媒体使用隔离目录及模拟服务。

## 从源码构建

需要 macOS、Xcode Command Line Tools 与 .NET SDK 8。测试素材生成另需 ffmpeg，**交付应用不依赖 ffmpeg**。

```bash
DOTNET="$(command -v dotnet)" bash scripts/build-mac.sh
```

脚本生成自包含应用、图标、本地签名与 DMG。默认 arm64。`ARCH=x86_64` 可选 Intel 构建目标，但本轮只交付经过实际构建和运行验证的 arm64 包。本地工具目录不包含在源码包中。

```bash
bash native/build.sh
dotnet run --project src/BiliDesk.Mac
```

## 验证

```bash
dotnet run --project tests/BiliDesk.Smoke -c Release -- --live
dotnet run --project tests/BiliDesk.Parity -c Release -- --native --live
python3 native/test_http.py native/build/self-test.mp4
dotnet run --project tests/BiliDesk.Navigation -c Release -- --native --live-cover
```

原生测试需要先生成合成媒体：

```bash
ffmpeg -hide_banner -loglevel error -y -f lavfi -i testsrc2=size=640x360:rate=30 -f lavfi -i sine=frequency=440:sample_rate=48000 -t 4 -c:v libx264 -pix_fmt yuv420p -c:a aac -movflags +faststart native/build/self-test.mp4
```

验证区分编译、模拟服务、真实公开 API、原生解码、界面截图与真人账号操作。检查视频帧、音轨和时钟不等于扬声器人工听音。结果见 [功能对照](<docs/upstream-parity.md>)。

## 数据与排错

默认数据目录为 `~/Library/Application Support/BiliDeskMac`；环境变量 `BILIDESK_DATA_DIR` 指定隔离测试目录。设置、会话和进度使用 0600 文件权限，属于本地 JSON 存储，不是 Keychain 加密。应用数据目录权限为 0700。

- 接口失败：检查网络并刷新；第三方服务可能调整或限流。
- 登录过期：重新扫码，或打开官方网页登录补全会话。
- 首播仍久：先确认已替换到 0.4.2。若状态提示兼容预载，说明当前源未走分段播放；可切线路或选择较低画质重开。
- 清理缓存：设置页分别统计与清理图片 / 自动视频缓存，不动用户主动下载；手动清理视频缓存前先关闭播放器。
- 只有主界面没有播放窗口：用完整构建脚本生成应用；单独 `dotnet build` 不生成 Swift 播放器。

## 源码与许可证

[核心业务层](<src/BiliDesk.Core/>) · [Mac 界面](<src/BiliDesk.Mac/>) · [原生播放器](<native/main.swift>) · [构建脚本](<scripts/build-mac.sh>)

上游基线 `717a9878da9cc975c8756659e854d8d424ccee49`，上游目录保持原样，没有创建提交或推送。项目沿用 [GPL-3.0](<LICENSE>)，改动说明见 [NOTICE](<src/BiliDesk.Core/NOTICE>)；依赖各自遵循其许可证。
