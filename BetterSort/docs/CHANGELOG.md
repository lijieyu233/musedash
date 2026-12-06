# BetterSort 变更历史

> 每个版本的发布说明另见 [GitHub Releases](https://github.com/Thedeergod666/BetterSort/releases)；本文件累积主要版本记录（按 README 精简前的"近期变更"段迁移）。

## v0.6.35 → v0.6.36

- **v0.6.36 · 信息窗 md/moe 名次改全局口径（对齐罗卜子/Euterpe 网站）**：`#N` 从"当前难度档内的原版谱名次"改为"当前展示档谱面的实绩在**全部已打谱面**里的全局名次"，与网站同口径——**谱面粒度**（同一首歌大触/隐藏各算一条）、**全难度混合**、md 侧**含 Euterpe 自定义谱**（`Euterpe/Save.json` 成绩 × `Euterpe_Charts/*/manifest.epk` 里的定数，manifest 为 MessagePack，内置极简解码器；没装 Euterpe 自动降级为纯原版）。起因：Cheshire's Dance mod 显示 md#36 而网站 #46——压在中间的是隐藏谱成绩和自定义谱成绩（HECATONCHEIR 10.807、Enceladus 10.905、Chip-Edge 10.678 等实锤），旧口径全部看不到。moe 侧参评集合按 `moe_rank.json` 收录过滤（moe 只索引其榜单成绩，本地记录更多，不滤会偏小）；名次键改 `(uid, 展示档)`，切档即看对应谱面条目。已知边界：Euterpe 服务器可能保留本地已删自定义谱的成绩，mod 算不到那几条，名次可能比网站靠前 1~2 名。
- **v0.6.36 · md 定数表接 Euterpe 数据源**：装了 Euterpe 时优先读 `UserData/Euterpe/vanilla-table.json`（随 Euterpe 自动更新、与罗卜子网站同源同版本），与手动拖入的 `md-source.json` 按文件修改时间取新，`md.json` 兜底——解决手动快照过期后定数与网站错位的问题（本机实测：08-30 快照 vs 09-27 表在高分区已有新包补条目与定数修订）。
- **v0.6.36 · 侧边选歌器列序交错重排**：`md moe md分 moe分` 改为 `md md分 moe moe分`——定数与自己的分数列相邻成对，与列头 `>>` 装饰（`md >> md分`）配对一致；旧列序里第一个 `>>` 落在 moe 与 md分 之间，读起来像 "moe>>md分" 串对。

## v0.6.28 → v0.6.35

- **v0.6.35 · 窗口点歌跳转修复**：点歌改走游戏原生 `PnlStage.ChangeMusic`（玩家在游戏列表点歌的同一条路径，联动 `m_CurSelectedMusicInfo` / `m_CurSelectedMusicIdx` / 详情面板 / 试听 / FSV 选中）。旧版只直写 `fsv.selectItemIndex`——改的是 FSV 视觉层，游戏权威选中还停在跳转前的旧歌，之后任何一次 FSV 重画（`RefreshMusicFSV` 重建会重置滚动位置）或按旧选中的恢复流程，都会把选中/视口抢回旧歌（"窗口里点歌跳转失败"的根因）。跳转成功后取消 Close 登记的下一帧重排（冗余且会按旧选中把视口拉回旧歌）；ChangeMusic 失败才兜底直写索引。另：首字母表静态字段复位到使用点之前——v0.6.33 重构把 `_entries` 挪到类尾，静态初始化顺序让 `BuildOverrides` 读到 null，点首字母排序即崩（v0.4.5 同款事故复发）。
- **v0.6.35 · 改外置 MuseDashMirror 依赖**：放弃 ILRepack 内嵌（连带删除 ILRepack.targets 与 ILRepack.Lib.MSBuild.Task 包），`BetterSort.dll`（未合并）+ `MuseDashMirror.dll`（3.4.2）两个文件都放 Mods/，发版 zip 同时附带。MelonLoader 把 MuseDashMirror 当独立 mod 加载（它自带 MelonInfo）；BetterSort 的 Main 覆写从不调 base、不订阅它的任何事件、字体走 `SortIndicator.LoadCjkFont` 反射按需加载，多出的 Main 实例只是空转——零代码改动即切换。Mods/ 里只保留一份 MuseDashMirror.dll，与其他 mod 共用时保留更新的那份；单独获取走最新版直链（[releases/latest/download](https://github.com/MDMods/MuseDashMirror/releases/latest/download/MuseDashMirror.dll)）。
- **v0.6.34 · 曲包时间排序改按 moe 曲包编码序**：旧实现查 packs.json 静态日期表，但那张表的键是 Steam DLC 视角的序号，和游戏 `albumJsonIndex`（= moe /albums 的 ALBUM 序号）错位——日期挂错包，albumJsonIndex ≥ 21 的包还全部落"未知日期"尾段，顺序必然错乱。现直接按编码序：主键 `albumJsonIndex`（随游戏更新递增，即曲包实际收录顺序），次键包内歌序号（uid 后缀）；方向只反转包序，包内固定按编码升序。packs.json 同步重生成：键位对齐 moe 序号（1–101），只留 `name_zh` 作离线曲包名兜底，废弃错位的 `first_release` 字段与 `SongInfo.PackReleaseDate` 死链路。
- **v0.6.33 · 全量代码审查修复**：P1×7 + P2×15（原子写残留 .tmp 清理、BPM 等解析先归一、未知 SortMode 不再抛出等）。
- **v0.6.28 · 进出详情页卡顿优化**：SongInfo 按 uid/(uid,难度档) 记忆化（曲库静态字段整个会话不变，转场重建只剩字典查询）；排序结果与列表现状一致时跳过写回+重画；游戏与本 mod 同帧的双份 FSV 全量重画合并为一份；数据层（日志扫描/成绩合并/榜单导入/定数刷新/曲包名）有真实变化才失效缓存——普通转场零重建。顺带修复 `[Bonus]` 类曲名半角 `]` 未剥导致首字母排序落错桶。
- **v0.6.30–32 · 回选曲视口重锚定**：打完歌回选曲界面，选中与视口自动对准**刚打的那首歌**。根源：排序改变列表顺序后，游戏按旧索引恢复就把选中/视口落到列表中部另一首歌上。锚点取战斗场景持久的 `selectedMusicInfo`（游戏恢复流程会改写"当前选中"，不能作锚）；面板就绪后核对选中 uid 与滚动位，错位走游戏原生 `ChangeMusic` + `ScrollToDataIndex` 拉回，玩家开始导航即停手。v0.6.32 回退了中途引入的索引同步——它导致 slot3 战斗必现 Euterpe OnBattleStart 空引用崩溃。
- **审计修复**：排序点击改走批量设置 API，消除"新模式 + 旧方向"中间态（事件推迟到值落定后统一触发）；修复侧边栏行宽死区（">>"装饰计入布局导致列头右偏 18/36px、面板外可点死区）；修复本 mod 自建 Font 每次场景往返泄漏一个实例；moe 排名账号切换防护（旧账号排名不再并入新账号落盘污染）；F8 仅在选歌列表界面响应；绑定中的行加点击门禁（防重绑期显示旧排序数据时跳错歌）。
