# BetterSort 开发者笔记

> README 精简时（v0.6.35 后）迁出的维护者向内容：排序数据源与算法、界面语义细节、
> Hook 原理、目录结构、部署验证清单、深水区已知限制。玩家向文档（是什么 / 安装 / 使用 / 配置）
> 见 [README](../README.md)，发版流程见 [RELEASING.md](RELEASING.md)。

## 排序模式与数据源

### 排序模式（10 种）

| 排序模式 | 默认方向 | 数据源 |
|---|---|---|
| 默认（官方排序） | 透传 | — |
| 达成率 ↓ | 降序 | 运行时成绩库（存档投影）+ 日志解析 `result_acc`，双键取最优 |
| 分数 ↓ | 降序 | 运行时成绩库 + 日志解析 `result_score`，双键取最优 |
| mdb50 ↓ | 降序 | 萝卜子 md 定数：优先 Euterpe 的 `UserData/Euterpe/vanilla-table.json`（随 Euterpe 自动更新，与网站同源），其次手动放的 `md-source.json`/`md.json` |
| **md分数 ↓**（v0.6） | 降序 | 实际获得定数 = `(a-a²+a⁴)×md定数`，a 为达成率小数 |
| moeb50 ↓ | 降序 | `https://api.musedash.moe/diffdiff` 自动拉取 + 缓存 |
| **moe分数 ↓**（v0.6） | 降序 | 实际获得定数 = `(a-a²+a⁴)×moe定数`（moe 站 Record Performance 公式） |
| 曲包上线时间 ↓ | 降序 | moe 曲包编码（游戏 `albumJsonIndex` = moe /albums 的 ALBUM 序号，随游戏更新；v0.6.34 弃用静态日期表） |
| 首字母 A→Z | 升序 | 拼音查表（CJK）+ ASCII 顺序 |
| BPM ↓ | 降序 | 游戏运行时 `MusicInfo.bpm` |

> **实际获得定数（v0.6）**：moe 站帮助页公开的 Record Performance 公式
> `(acc - acc² + acc⁴) × relative`——acc 为达成率小数（0~1），relative 为谱面定数。
> 已用 moe 站 player API 的总 R.L.（前 50 表现按 1, 0.8, 0.8², … 加权平均）精确复现验证。
> AP（100%）时表现 = 定数本身。mdb50/moeb50 即两个定数体系下"表现值"排名前 50 的曲目集合。

> **成绩数据源（v0.4.3 重做）**：
> 1. **运行时成绩库**（权威，含全部历史）：`MusicTagHelper.s_AdditionalConditionsMgr.m_CompleteSongInfos`
>    ——游戏存档在内存里的投影（选曲界面"未通关/未FC/无S"筛选就靠它）。只在内存叠加，
>    不写入 scores.json。游戏尚未加载存档时静默跳过，下次刷新重试。
> 2. **日志解析**（补 FC 标记 + 双保险）：`SavedSongResult` 不带 FC 位，FC/AP(达成率100%)
>    以日志为准；运行时达成率 ≥99.995% 也判 AP+FC。
> difficultyLevel 基数与达成率刻度无官方文档，用日志缓存交叉验证自动判定（结论打在诊断日志里）。

> **数据键约定（v0.4.2 修正）**：游戏 UID 是 `{专辑序号}-{歌序号}`（如 `43-53`），**与难度无关**；
> 难度来自游戏日志 `music_difficulty`（1 基：1=萌新 … 5=弹幕）和 moe API（0 基）。
> 成绩/定数缓存键为 `{uid}-{0基难度}`，例如 `43-53-2` = 该歌大触难度。

> **排名数据源（v0.6.24 修复后）**：moe 玩家接口（`https://api.musedash.moe/player/{账号ID}`，
> 账号 ID 从游戏日志 `#account_id` 提取）为第一来源——返回该玩家全部成绩的 moe 排行榜
> 位次（0 基 `i`，+1 即真实名次，含 999+），全量覆盖玩过的曲目，落盘 `moe_rank.json` 离线可用。
> 游戏运行时排名缓存（`TempRankDataManager.m_SelfRankReportDatas` + `PnlRank.m_SelfRank`，
> 经 `LeaderboardRepository.ImportFromRuntime` 收集）作兜底——它只覆盖本会话玩过/看过的歌。
> moe 不可用时自动落到运行时缓存。榜单按 **曲目 UID + 难度** 粒度查询，不按曲包键
> （同曲包的歌不能共享一个名次）。
>
> **信息窗 md/moe 全局名次（v0.6.36 重做口径）**：`#N` = 当前展示档谱面的实绩
> （`(a-a²+a⁴)×定数`）在玩家**全部已打谱面**里的名次，与罗卜子/Euterpe 网站、
> musedash.moe 玩家页同口径——**谱面粒度**（同一首歌的大触/隐藏各算一条）、
> **全难度混合**（不再只排当前难度档）、md 侧**含 Euterpe 自定义谱**
> （`Euterpe/Save.json` 成绩 × `Euterpe_Charts/*/manifest.epk` 定数）。
> 旧版只排"当前难度档内的原版谱"，和网站全局榜对不上（典型差 10 名上下：
> 混在里面的隐藏谱成绩 + 自定义谱成绩 mod 都看不到）。moe 侧参评集合按
> `moe_rank.json` 收录过滤（moe 只索引其榜单上的成绩，本地游戏记录更多，
> 不过滤会普遍偏小）。已知边界：Euterpe 服务器可能保留本地已删自定义谱的成绩，
> 那部分条目 mod 算不到，名次可能比网站略靠前 1~2 名。

## 界面语义

### 入口与面板（v0.6.20 重排）

- **底部排序按钮条**（右下角横向平铺）：默认 / 完成度 / md定数 >> md分数 / moe定数 >> moe分数 + 展开进侧边栏（定数与分数之间的 ">>" 是装饰，呼应信息窗行格式）；当前模式橙色高亮并带 ↑/↓ 方向箭头，**点同一个按钮 = 翻转升降序**；"默认"恢复游戏官方顺序。排序只对当前列表原地重排,不碰玩家的等级/标签筛选（列表成员永远由游戏管理）。详情页/主菜单自动隐藏。
- **左下角难度档位条**：萌新/高手/大触/隐藏/弹幕（默认大触）——只决定**信息窗**显示哪个难度的数据,不影响排序和列表;该档无谱面时信息窗数据区全 "—"（Lv 显示 --）。点信息窗本身或选中难度间轮换;轮换含"隐藏窗"态:信息窗整个隐藏(侧边栏 hover 也不弹),原位置留淡提示热区,点一下回萌新。
- **歌曲信息窗**（左侧空带,舞萌 DX 风格）：曲师·谱师/曲包/档位·等级/md·moe 定数/md·moe 分数/达成率/分数/全球排名/FC·AP/BPM + 曲绘背景水印。侧边栏开着时跟随 hover 行变化,无 hover 时显示当前选中曲目。
- **右侧侧边选歌器面板**（F9 或"展开"）：990 px 宽,75% 屏高,垂直居中,深底半透明;行对象池化,切排序不再卡顿
  - 排序按钮栏（10 个）：默认 / 达成率 / md分数 / md定数 / moe分数 / moe定数 / 分数 / 首字母 / 曲包时间 / BPM
  - 列标题（13 列）：编号 / 曲名 / 档位 / 难度 / md / moe / md分 / moe分 / 达成率 / 分数 / 排名 / FC·AP / BPM（编号=当前排序位次,1 开始）
  - 随机曲目（"?"占位）在任何排序下都固定在列表最末
- **数据源**：开窗瞬间从 `MusicTagManager.instance.m_DbMusicTag.m_StageShowMusicUids` 快照（即"游戏当前可见集合"）;曲包名从 moe 站 /albums 在线拉取+本地缓存（修复静态表过时）
- **F8 切排序模式**：游戏本体与侧边栏同步重排
- **点歌**：面板关闭 → Navigator 把已排好的列表写回游戏本体 → 设置 `FancyScrollView.selectItemIndex` 并调用官方 `ScrollToDataIndex` 滚到目标曲目

### 桶跟随筛选（v0.4.6 语义）

达成率 / 分数 / md / moe 列展示的难度档:
- 行难度 = 该曲**官方等级落在等级筛选范围（`m_DifficultyLevel`，即 "Lv.x~y"）内**的难度里，玩家最佳成绩（达成率优先，平局比分数）所在的一档；范围内全没打过则显示等级最高的一档（成绩 "—"）。
- **没有难度锁**：实测界面选"全部"时 `m_SelectedDiffTglIndex`=3，与难度筛选对不上——它实际是"当前歌曲面板上最后点选的难度"（0 基），**不是**难度筛选锁。v0.4.5 把它当锁定档位是误读，v0.4.6 起移除锁定逻辑，只留诊断日志。
- `m_DifficultyLevel` 是 **0 基存储**（界面 "Lv.11~10" 时字段值 [9,10]），代码统一 +1 换算回 1 基展示等级，夹取到 1..13 防脏数据。
- 历史演变：v0.4.2~0.4.3 固定大触档；v0.4.4 取"全难度最佳"，Lv.10~11 筛选下会混入高手 7/8 级行；v0.4.5 修正方向但字段基数/锁语义仍错；v0.4.6 起为上述语义。
- `UseFilterBucket = false` → 固定大触档。

### 位置约定

游戏选曲界面里 Random 是最后一首（右端）。所以**左（前）= 高/新/好**，Random 永远固定在最后。

## Hook 原理

**v0.3 起新策略（v0.4.2 修正同步刷新与滚动）**：
- `SortPatch`（`Patches/SortPatch.cs`）仍在 `MusicTagManager.RefreshStageMusicInfoByDiffAndCondition` Postfix 触发，但 **当 `UseSelectorWindow=true` 时早退**，不再 mutate 游戏列表。
- 玩家在窗口里点歌时，`SelectorWindow.HandleRowClick` → `Navigator.JumpTo` → `SortPatch.ApplySortedList`（同一个文件里新加的 internal API）显式写回游戏列表。
- 写回后 `ForcePnlStageRefresh` **直接调用** `PnlStage.RefreshMusicFSV()` 立刻同步重画（interop 投影里该方法为 public；v0.4.1 用 `NonPublic` 反射永远找不到，一直静默回退到延迟的 SetDirty，导致曲绘错位）。
- 随后 Navigator 用游戏官方 API 跳转：`FancyScrollView.selectItemIndex = 目标索引` + `ScrollToDataIndex(目标索引, 0.25s)`（均为反编译确认的 public 成员，不再反射猜名字）。
- 设置 `UseSelectorWindow=false` 时，`SortPatch.Apply` 保留 v0.2 原地修改行为。

## 部署验证清单

部署（`dotnet build -c Release -p:BS_DEPLOY=1`）后按此走一遍：

1. 退出 Muse Dash
2. 跑部署命令
3. 启动 Muse Dash
4. MelonLoader 控制台应有 ``[BetterSort] v${MelonBuildInfo.ModVersion} 已初始化。排序模式:Default`；mod 列表会多一行 `MuseDashMirror`（外置依赖被当独立 mod 加载，属正常现象）
5. 进入选曲界面：右下角出现"排序 ▾"按钮，左下角出现 5 个难度 chip，左侧出现歌曲信息窗
6. 点击排序按钮 → 弹出菜单；点"完成度"等模式 → 游戏列表立即重排；点"展开" → 右侧弹出侧边栏
7. 点左下角难度 chip → 该难度无谱面的歌从列表隐藏；再点一次恢复
8. 侧边栏里滚动 → 行被裁剪在滚动区内（不再覆盖顶栏/列标题）；hover 某行 → 左侧信息窗跟随变化
9. 点列表里的任意一行 → 面板关闭，游戏本体的列表瞬间变成面板里的顺序（曲绘重排），并跳到那一首
10. 按回车进入歌曲详情页 → 右下按钮/难度 chip/信息窗全部隐藏；按 Esc 返回列表 → 全部恢复

## 深水区已知限制 / 实现细节

- **AP 状态**：日志没 `isPerfect` 字段；运行时达成率 ≥99.995% 判 AP（accStr 精确到 0.01%，全历史覆盖）。
- **FC 历史重建（v0.6.25）**：`SavedSongResult` 只有 7 个字段（无 FC/miss 位），实测 FC ⇔ 该次游玩 miss==0 ⇔ 连击数达到谱面总物量（与榜内 `miss` 字段交叉验证）。mod 从日志提取物量（本人 FC 游玩的 result_combo + 榜内 miss==0 记录的 combo，落盘 `notes.json`），运行时对存档每条记录按 `combo ≥ 物量-1` 重建 FC（容差 -1：拳头键物量随角色浮动，实测同谱面 FC 918/919）。物量未覆盖的谱面仍以日志 FC 记录为准——打得越多补得越全。
- **信息窗 md/moe 全局名次（v0.6.26 全量化，v0.6.36 全局化）**：按实际获得定数对**全难度已打谱面 + Euterpe 自定义谱**排全量名次（不截断前 50），前 50 名强调色、51+ 正常色；名次键 `(uid, 展示档)`——切档看的是对应谱面条目的名次。
- **md 定数来源（v0.6.36 起）**：装了 Euterpe 时优先读 `UserData/Euterpe/vanilla-table.json`（随 Euterpe 自动更新、与罗卜子网站同源），与手动放的 `md-source.json` 按文件时间取新；都没有再用旧 `md.json`。萝卜子 BOT 本体仍无公开 API，在线自动刷新依旧只覆盖 moe 定数。
- **侧边栏行内曲绘（可行性评估，未实装）**：
  - **结论：中等可行，工作量大，建议 v1.x 再做。**
  - **来源**：游戏的选曲 cell 用 `MusicStageCell.SetCoverLogic` 按官方管道加载曲绘，内部经 Addressables/`Image`（`m_StageImg`）。官方没有公开"按 uid 拿 Sprite"的同步 API。
  - **方案 A（借用游戏缓存的 cell，最稳）**：游戏 FSV 的可见 cell 上有现成的 `m_StageImg.sprite`。侧边栏开窗时遍历 `PnlStage.musicFancyScrollView` 的 cell 子物体，把 sprite 按 cell 对应的 uid 抄进我们行里的 `Image`。优点：零网络、零资源管理、与游戏显示完全一致；缺点：只能覆盖"游戏当前渲染过的 cell"（约可视区 ± 若干），滚出可视区的歌第一次 hover 可能没有图。
  - **方案 B（musedash.moe 封面接口）**：Euterpe mod 证明了外部封面可取——它在 `%LocalAppDataLow%/PeroPeroGames/MuseDash/ImageCache/` 缓存了 27 张 png（文件名是内容 hash）。moe API 有封面端点，但封面 URL/命名约定没有公开文档，需要抓包确认；下载是异步的，要处理失败/超时/缓存淘汰。
  - **方案 C（自建 AssetBundle/直读游戏资源）**：绕开 Addressables 自己解包。工程量最大，游戏更新易碎，不推荐。
  - **性能注意**：行高只有 28 px，~600 行全部直挂 `Image` 的内存与批次开销可观；即便实装也应"仅 hover/可见时加载 + Texture2D 缓存上限"。行高加到 ~64 px 才有观赏价值，但这会牺牲单屏行数。
  - **推荐路径**：先做方案 A（约 100~150 行代码，一两次会话可完成），hover 无图时显示现有占位色块。
- **成绩缓存**：`UserData/BetterSort/scores.json` 只存日志解析结果，带 `cache_version`；运行时成绩库每次刷新从游戏内存重新收集，不落盘。

## 目录结构

```
BetterSort/                            ← 项目根（平铺，没有 BetterSort/ 子目录）
├── BetterSort.csproj                 # 项目文件，net6.0 + MuseDashMirror NuGet（外置 mod 依赖，v0.6.35 起不再 ILRepack）
├── Directory.Build.props             # 自动从 MD_DIRECTORY 解析 $(MelonNET6) 等
├── README.md                         # 玩家文档：是什么 / 安装 / 使用 / 配置
├── Main.cs                           # MelonMod 入口（继承 MuseDashMirror.Main）
├── SettingManager.cs                 # MelonPreferences 封装
├── MelonBuildInfo.cs                 # Mod 元数据
├── GlobalUsings.cs                   # 全局 using
├── Sort/                             # 排序引擎
│   ├── SortMode.cs                   # 枚举
│   ├── SortEngine.cs                 # ApplySort + FormatIndicator
│   ├── SongInfo.cs                   # 单首歌的快照 POCO
│   └── Comparers/
│       ├── AllComparers.cs           # 9 个 IComparer<SongInfo>
│       └── FirstLetterKey.cs         # 拼音首字母查表
├── Data/                             # 数据层
│   ├── ChartNotesRepository.cs       # 谱面总物量缓存 notes.json（FC 历史重建用）
│   ├── DifficultyRepository.cs       # moe 定数自动拉取 + md stub
│   ├── LeaderboardRepository.cs      # 运行时排名缓存收集（排名兜底来源）
│   ├── LogScoreParser.cs             # 扫 PeroLog 日志拿最佳成绩(FC 标记 + 交叉验证基准)
│   ├── MoeRankRepository.cs          # moe 玩家接口全量排名（主来源，落盘 moe_rank.json）
│   ├── PackRepository.cs             # 曲包元数据 + 内置 packs.json + 在线曲包名缓存
│   ├── RuntimeScoreSource.cs         # 运行时存档投影 m_CompleteSongInfos(权威历史)
│   ├── RuntimeRankSource.cs          # 运行时排名缓存 m_SelfRankReportDatas(官方排名投影)
│   └── ScoreRepository.cs            # 玩家分数(运行时成绩库 + 日志合并)
├── Patches/
│   ├── RandomSelectionTracker.cs     # 随机占位条追踪 + FSV 重画同帧去重(帧末补刷)
│   └── SortPatch.cs                  # Harmony Postfix on MusicTagManager（官方重建后叠加排序）+ ReapplySortNow
├── UI/
│   ├── SortIndicator.cs              # 共享 CJK 字体（入口按钮已取消）
│   ├── StageVisibility.cs            # 选歌列表可见性检测（PnlStage/PnlPreparation/FSV 面板状态）
│   ├── SortPopupMenu.cs              # 底部排序按钮条（横向平铺，原地重排不碰筛选）
│   ├── DifficultyBar.cs              # 左下角难度档位条（只影响信息窗，默认大触）
│   ├── CoverArtProvider.cs           # 曲绘来源（借用游戏 FSV cell sprite）
│   ├── SongInfoPanel.cs              # 歌曲信息窗（曲师谱师/锁定难度档/点击轮换/隐藏热区）
│   ├── HotkeyListener.cs             # F8 循环 / F9 开窗
│   ├── UiSelect.cs                   # UGUI 选中态清理（防回车被路由给按钮重复触发）
│   ├── ViewportReanchor.cs           # 打完歌回选曲，选中/视口重锚定到刚打的歌
│   └── SelectorWindow/               # v0.3 新增：独立选歌器窗口
│       ├── SelectorWindow.cs         # Canvas + ScrollRect(RectMask2D) + Header + 排序按钮栏 + hover 计算 + 行池化
│       ├── SongRowView.cs            # 单行（13 列 + Create/Bind 池化复用 + 共享点击中继）
│       └── Navigator.cs              # 点击 → 写回游戏 + RefreshMusicFSV + 官方 ScrollToDataIndex
├── Resources/
│   └── packs.json                    # 曲包名离线兜底表，键 = moe 曲包序号（嵌入资源）
├── Properties/
│   └── AssemblyInfo.cs
├── artifacts/                        # .NET SDK 输出（编译产物，不提交）
│   ├── bin/                          # 最终 DLL
│   └── obj/                          # 中间文件
└── docs/                             # CHANGELOG.md 变更历史 + DEV_NOTES.md 本文件 + RELEASING.md 发版流程 + README 截图
```
