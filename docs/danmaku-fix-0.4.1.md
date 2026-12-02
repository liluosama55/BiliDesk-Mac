# 0.4.1：修复弹幕卡顿、字形与按钮排列

适用 Apple Silicon、macOS 13+。安装包为本地 ad-hoc 签名，尚未做 Apple Developer ID 公证。安装时先退出旧版主窗口和独立播放器，再替换应用；账号与设置保留。

## 本轮修复

| 用户现象 | 原因 | 修复 |
| --- | --- | --- |
| 弹幕一顿一顿移动 | 弹幕位置跟着 0.1 秒一次的状态轮询更新，约 10 Hz | 独立 30–120 Hz 计时器，按所在屏幕最高刷新率设定；只从 AVPlayer 读取媒体时间，不改变视频速度 |
| 字体空心、颜色及边缘怪异 | 每次刷新重画带百分比描边、阴影与透明度的文字 | 字形按 Retina 倍率生成透明位图；实心 sRGB 字色、轻黑阴影，透明度只在图层应用一次，明确清空位图背景 |
| 弹幕互相盖住、行不齐 | 正向、逆向、顶部、底部各有独立轨道表，实际却占用相同位置 | 共用物理行与碰撞预约；同向保留尾部间距，反向 / 固定弹幕等待整行释放，满轨丢弃该条而非重叠 |
| 点赞等按钮上下错位、相互挨着 | 临时创建的按钮带边距，成员按钮没有；默认内边距不同 | 全部统一 36 逻辑点高度、内边距、8 点间隔和居中对齐，窗口窄时整行换行 |

位置使用当前播放时间计算，暂停时停止位移，跳转 / 切换倍速不积累计时误差；调整窗口大小时重新排轨。字形缓存限定 256 项与 32 MiB 缓存预算，正在显示的图层持有自己的位图引用。

实现：[弹幕渲染器](<../native/DanmakuOverlay.swift>)、[原生播放器接入](<../native/main.swift>)、[详情按钮](<../src/BiliDesk.Mac/FeaturePages/VideoDetailsWindow.cs>)。

## 验证方法与结果

### 布局、字形与跳转

[独立原生回归](<../native/test_danmaku.swift>)生成 120 条交错模式、长短不同的弹幕，故意逆序输入，在 400 个时间点检查可见文字矩形碰撞，同时检查：

- 跳回之前的时间，可见条目恢复一致。
- 调整窗口尺寸后重新排轨。
- 关闭原始弹幕颜色时，位图包含实心白色像素，没有原先红色填充。
- 关闭 / 重开与清空弹幕时没有残留图层。

[布局日志](<../artifacts/0.4.1-danmaku-layout.log>)：`Failures: 0`。

### 播放与更新频率

[Parity 原生测试](<../tests/BiliDesk.Parity/Program.cs>)通过真实 AVPlayer 播放合成媒体，加载四种普通弹幕，记录独立更新次数和可见碰撞数。测试要求约 2 秒内至少 45 次弹幕更新，避免原先约 20 次更新的 10 Hz 路径再次通过。

[原生结果](<../artifacts/danmaku-native-result.json>)记录实际更新次数、视频时间、解码帧、音轨与碰撞数；[完整日志](<../artifacts/0.4.1-parity.log>)记录测试结果。更新次数是应用渲染计数，不是硬件呈现 FPS；不同屏幕、系统负载和弹幕密度会影响实际体验，不承诺所有设备恒定 120 FPS。

此外复跑 [HTTP 单 / 双流播放](<../artifacts/0.4.1-http.log>)与 [完整列表、封面、切集、连播和侧栏](<../artifacts/0.4.1-navigation.log>)，防止弹幕改动影响原有播放。

### 画面检查

已检查 [普通弹幕叠层](<../artifacts/danmaku-overlay.png>)、[实心白字](<../artifacts/danmaku-0.4.1-white.png>)和 [125% 暗色详情按钮](<../artifacts/0.4.1-details.png>)。叠层截图背景透明，图像查看器可能用黑色显示透明区域；不代表视频画面变黑。

## 重现命令

在项目根目录执行，需要 Xcode Command Line Tools、.NET 8 与已生成的合成测试媒体。媒体生成步骤见 [README](<../README.md#验证>)。

```bash
bash native/build.sh
xcrun swiftc -swift-version 5 -O -target arm64-apple-macosx13.0 \
  -framework AppKit -framework AVFoundation \
  native/DanmakuOverlay.swift native/test_danmaku.swift \
  -o native/build/test-danmaku
native/build/test-danmaku
dotnet run --project tests/BiliDesk.Parity -c Release -- --native
python3 native/test_http.py native/build/self-test.mp4
dotnet run --project tests/BiliDesk.Navigation -c Release -- --native
```

想统一白色弹幕，可在设置取消“使用原始弹幕颜色”；保留勾选则按 B 站原始 RGB 显示。普通弹幕修复不包含高级代码 / BAS 渲染，也不改变原有 DASH 预载机制。
