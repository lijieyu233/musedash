# Muse Dash 准确度排序

SegmentPractice 0.4.10 修复音符显示、长条复用和条头判定，准确率与时间进度移到底部血条上方。完整长条实测和截图见 verification/seek-0.4.10。

安装位置：`F:\SteamLibrary\steamapps\common\Muse Dash`。

2026-11-02 安装 BetterSort 后，已更新为本地修复版 0.6.36.2；依赖 MuseDashMirror 3.4.2、MelonLoader 0.7.3，.NET 6.0.36 使用游戏目录内的便携运行库。2026-11-05 分段练习更新到实验版 SegmentPractice 0.4.0，见本文末尾。

## 使用

1. 从 Steam 正常启动 Muse Dash。
2. 在原有筛选窗口选择难度范围，例如截图里的 8～8，然后确认。
3. 选曲页底部的“准确度”用于准确度排序。再次点击同一按钮可切换升降序；切换后会定位到排序首项。
4. 点击“默认”恢复游戏原有曲目顺序。

排序按钮位于选曲页，不是截图中筛选弹窗里的新标签。插件会对筛选后的选曲列表排序；没有成绩的歌曲排在已打过的歌曲后面。同一首歌有多个难度落在筛选范围内时，使用其中最高准确度的成绩。

配置文件：`F:\SteamLibrary\steamapps\common\Muse Dash\UserData\BetterSort.cfg`。

```toml
[BetterSort]
SortMode = "Achievement"
SortAscending = true
ShowIndicator = true
UseFilterBucket = true
UseSelectorWindow = false
RefreshDifficultyData = false
```

BetterSort 还自带分数等排序模式、信息窗和 F9 选歌器。它的完整功能和依赖以[上游说明](https://github.com/Thedeergod666/BetterSort/tree/v0.6.36)为准。

## 验证状态

- BetterSort 下载包 SHA256 与作者发布的校验文件一致。
- 两份 .NET 运行库包 SHA512 与微软发布元数据一致。
- 安装文件与下载包逐文件比较 SHA256，结果见 `verification/static-checks.json`。
- 原游戏文件的大小和修改时间与安装前清单一致；安装时没有覆盖同名原文件。
- **2026-11-03 已启动并检查运行日志**：Muse Dash 6.8.0 成功加载 BetterSort 0.6.36 和 MuseDashMirror 3.4.2，进入 `UISystem_PC` 选曲场景；插件读取到 422 条运行时成绩，创建了底部排序条，并确认排序 hook 已触发。日志识别的游戏等级筛选为 8～8，配置仍为达成率升序。
- **验证边界**：两次窗口截图分别返回 `FrameArrived timed out` 和 `window capture timed out`，未目视核对按钮布局或曲目升降序；尚未操作验证切换排序方向。
- 日志成绩解析出现 DateTime 越界警告，本次由游戏运行时成绩源成功补入 422 条记录；在线定数与曲包名称请求返回 502。这些警告不代表运行时准确度数据未读取，但相关日志补充数据和在线信息未验证。

## 停用与文件

关闭游戏后，把游戏目录中的 `version.dll` 改名为 `version.dll.disabled` 即可停用 MelonLoader 和本次新增插件；改回原名可重新启用。保留 `UserData`，避免丢失插件配置。

- `packages/`：上游下载包和校验文件。
- `BetterSort/`：上游 v0.6.36 源码加本地修复（首次扫描时间越界、排序后定位首项、实际列表诊断）。
- `verification/`：安装前清单、安装记录、运行库来源和静态检查结果。
- `Verify-Install.ps1`：重新核对安装文件，不启动游戏。

来源：[BetterSort 0.6.36](https://github.com/Thedeergod666/BetterSort/releases/tag/v0.6.36)、[MelonLoader 0.7.3](https://github.com/LavaGang/MelonLoader/releases/tag/v0.7.3)、[微软 .NET 6 发布元数据](https://builds.dotnet.microsoft.com/dotnet/release-metadata/6.0/releases.json)。

## 分段练习与时间跳转

源码和编译产物在 `SegmentPractice/`。游戏默认关闭练习，手动跳转才启用。实测记录与游戏截图保存在 `verification/seek-0.4.8/`。

进入歌曲后按 Q 打开时间选择器，拖动进度条或输入秒数、分:秒，再按 Q 收起。按 F6 可直接选中当前时间。T 跳到所选时间并暂停，Ctrl+T 跳到所选时间并播放，S 暂停或继续。

0.3.0 已移除跳转、重练、失败重试和循环中的重开关卡调用，改为在当前场景复原音符与判定、血量，并重新对齐音乐和主时钟。暂停时跳转保持暂停；复位异常会暂停并显示错误。已去掉无实际效果的“略过 Ready Go”选项。正常首次进歌仍使用游戏原有开场。

停止循环后，本局仍保留练习标记；通过面板“返回选曲”，再重新进入歌曲即可正常游玩。代码已加入正常结算、成绩更新与上传的拦截钩子，但完整成绩隔离仍待实测。

0.1.1 已有 5 轮、53 个运行样本，最大音乐/谱面时间差约 14 ms，证据保存在 `verification/practice-0.1.1-clock-results.json`。0.2.0 的跳转仍重载关卡，实测每次等待约 8 秒。0.3.0 改为关卡内复位后，用户遇到跳转卡住；快照中的谱面终点被清成 0，旧日志另有重复暂停注册警告。

0.3.2 调整为先 ResetAll、再重建判定和谱面终点；跳转/继续时恢复 DOTween；允许暂停状态下跳转和继续；复位前移除音符旧的更新/暂停注册，仅初始化一次，并使用对象本身的音符和场景编号。异常会打开面板显示具体复位步骤。跨起点长条、特殊谱面事件与连续循环均待用户实测。

用户测试 0.3.2 后报告长条反复 EARLY 和循环混乱。代码核对确认：`MusicData.isLongPressing` 是长条持续段的标记，不能在复位中统一清零；`GameTouchPlay.Init` 会新建触摸事件，而旧事件还留在 TouchScript 回调列表。0.3.3 保留长条标记，复位前移除旧输入事件，停止旧长条特效，移除旧控制器事件订阅，并对齐输入时间。效果待用户手动验证。

验证数据在 `verification/practice-status.json`。运行诊断在游戏目录的 `UserData/SegmentPractice/runtime-state.json`；进入练习后还会保留跳转前后的快照。

关闭游戏后，仅将 `Mods/SegmentPractice.dll` 改名为 `SegmentPractice.dll.disabled` 即可停用分段练习，排序插件不受影响。
