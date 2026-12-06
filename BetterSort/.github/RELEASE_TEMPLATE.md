## 安装

1. 退出 Muse Dash
2. 把 `BetterSort-v$VERSION.zip` 解压,里面的 `BetterSort.dll` 和 `MuseDashMirror.dll` **两个文件都**拖到游戏根目录的 `Mods/` 文件夹里
   - 如果 `Mods/` 里已经有 `MuseDashMirror.dll`(其他 mod 带的):保留一份即可,优先保留**更新的**那份
   - 单独获取依赖(最新版直链):[MuseDashMirror.dll (latest)](https://github.com/MDMods/MuseDashMirror/releases/latest/download/MuseDashMirror.dll)
3. 启动 Muse Dash,MelonLoader 控制台应出现 `[BetterSort] v$VERSION 已初始化`(mod 列表同时多一行 `MuseDashMirror`,属正常现象)
4. 进入选曲界面 → 右下角出现"排序 ▾"按钮、左下角出现难度档位条、左侧出现歌曲信息窗

详细验证清单见 [docs/DEV_NOTES.md 的"部署验证清单"](../docs/DEV_NOTES.md#部署验证清单)。

## 校验

每个 zip 对应一个 `.sha256` 文件,核对完整性:
```bash
sha256sum -c BetterSort-v$VERSION.zip.sha256
```

## 变更

<!-- 发版人在 Publish 前手动填写这一段:本次修了什么 bug、加了什么功能、breaking change 是啥。
     参考 README 里的"近期修复"段(c0a66ef 之前那些 commit 的格式)。
     留空也行,等用户反馈补 changelog。 -->

## 已知问题

参见 [Issues](https://github.com/Thedeergod666/BetterSort/issues)。
