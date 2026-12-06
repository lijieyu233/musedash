# BetterSort 发版流程

> 给维护者(你自己)的一份 cheat sheet:怎么改版本号、怎么打 tag、怎么发新版、怎么排查。
>
> 发版频率大约月更,流程保持极简——CI 只负责"推 tag → 自动创建 draft release",真正的 build + zip + 上传在本地完成。

---

## 1. 架构概览

```
┌──────────────┐  ① git push vX.Y.Z tag  ┌──────────────────┐
│   维护者     │ ───────────────────────→│  GitHub Actions   │
│  (你)        │                          │  release.yml      │
└──────────────┘                          └────────┬─────────┘
                                                  │ ② 仅创建 draft release
                                                  │   (不编译,见下)
                                                  ▼
                                         ┌──────────────────┐
                                         │  GitHub Release  │
                                         │  (Draft)         │
                                         │  含模板描述       │
                                         └────────┬─────────┘
                                                  │
            ┌─────────────────────────────────────┘
            ▼
   ┌────────────────────┐         ┌─────────────────┐
   │  维护者(你)         │ ──────→ │  GitHub CLI     │
   │  本地 build + 打 zip │         │  gh release upload│
   └────────┬───────────┘         └────────┬────────┘
            │                              │
            ▼                              ▼
   dist/BetterSort-vX.Y.Z.zip  ────→  Release 页 Assets
   dist/BetterSort-vX.Y.Z.zip.sha256
            │
            ▼
   ┌────────────────────┐
   │  网页点 Publish     │
   └────────────────────┘
```

### 为什么 CI 不编译

csproj 通过 HintPath 引用 30 多个 Muse Dash 本地 dll(`$(MelonNET6)` + `$(MelonAssemblies)`),见 [BetterSort.csproj](../BetterSort.csproj) 第 20-122 行。CI runner 上没装游戏就解析不到,CSC 报 CS0006。

**维护者(单人 + 月更)直接本地 build 更省事**——CI 跑不通的依赖,在本地一定能跑通。

### 升级路径(如果未来想完全自动化)

1. 新建私有仓 `Thedeergod666/MuseDash-Assemblies`,把本地 Muse Dash 的 `MelonLoader/net6/` + `MelonLoader/Il2CppAssemblies/` 拷过去
2. `release.yml` 加 build job:`actions/checkout@v4` 拉快照仓 → `dotnet build -c Release`
3. 移除本地 build 步骤

无需推翻当前方案。

---

## 2. 一次性配置

### 2.1 安装 GitHub CLI

```bash
# Windows
winget install GitHub.cli
# macOS
brew install gh
# Linux
sudo apt install gh
```

登录:
```bash
gh auth login
# 选 GitHub.com → HTTPS → Yes (authenticate Git) → Login with a web browser
```

验证:
```bash
gh release view
# 应列出 BetterSort 的所有 release(初次为空属正常)
```

### 2.2 安装 7-Zip(打 zip 用)

打 zip 用 `7za`(7-Zip 命令行版)。**Windows 用户**:

- 如果你机器上已有 `7z.exe` / `7za.exe`(比如坚果云自带 `C:\Program Files\Nutstore\bin-7.*\7ZipStandalone\7za.exe`),直接确保它在 PATH 里即可,无需额外安装
- 没装的话从 `https://www.7-zip.org/download.html` 下 `7-Zip Console` 版(standalone exe,无需 MSI 安装),解压到任意目录,把目录加到用户 PATH

```bash
# 验证
7za -h
# 应输出 7-Zip usage 帮助
```

macOS / Linux:
```bash
brew install p7zip       # macOS
sudo apt install p7zip-full  # Linux
```

---

## 3. 日常发布流程

### 3.1 改版本号 + 写变更说明

编辑 [MelonBuildInfo.cs:14](../MelonBuildInfo.cs),把:

```csharp
internal const string ModVersion = "0.6.27";
```

改成:

```csharp
internal const string ModVersion = "0.6.28";
```

同时去 GitHub release draft 页(本流程第 3.4 步会出现)把模板里的 `## 变更` 段填一下本次修了什么。

### 3.2 本地构建 + 打 zip + 算 sha256

```bash
export MD_DIRECTORY="E:/Game/Steam/steamapps/common/Muse Dash"
cd D:/Project/BetterSort

# 构建(v0.6.35 起不合并:产出未合并的 BetterSort.dll + 外置依赖 MuseDashMirror.dll)
dotnet build -c Release -p:BS_DEPLOY=1

# 准备发布目录(zip 带两个文件:BetterSort.dll + MuseDashMirror.dll,用户都拖进 Mods/)
mkdir -p dist
cp artifacts/bin/BetterSort/release/BetterSort.dll dist/
cp artifacts/bin/BetterSort/release/MuseDashMirror.dll dist/

# 打 zip
VERSION="0.6.28"
cd dist
# 注意:7za 默认输出 .7z,要 .zip 必须显式 -tzip(标准 7z 命令不需要)
7za a -tzip BetterSort-v${VERSION}.zip BetterSort.dll MuseDashMirror.dll
sha256sum BetterSort-v${VERSION}.zip > BetterSort-v${VERSION}.zip.sha256
cd ..
```

> ⚠ `dotnet build -p:BS_DEPLOY=1` 会自动把两个 dll 拷到 `$(GameFolder)\Mods\`。**发版前先把 Muse Dash 退了**,否则 dll 会被游戏进程锁住拷不过去。
> 嫌每次退游戏麻烦?可以拆开:先 `dotnet build -c Release`(不传 `BS_DEPLOY`),再手动 `cp` 到 dist/。

### 3.3 提交 + 打 tag + 推送

```bash
git add -A
git commit -m "v0.6.28: <一句话变更说明>"
git tag v0.6.28
git push origin main --tags
```

push tag 后 CI 会跑 `release.yml`:
1. 校验 MelonBuildInfo.cs 的 ModVersion 跟 tag 一致(不一致就 fail)
2. 自动创建 GitHub draft release,标题是 `v0.6.28`,描述用 [RELEASE_TEMPLATE.md](../.github/RELEASE_TEMPLATE.md)

### 3.4 上传资产 + 校验 + 发布

```bash
# 把本地 zip + sha256 塞进 draft release
gh release upload v0.6.28 \
  dist/BetterSort-v0.6.28.zip \
  dist/BetterSort-v0.6.28.zip.sha256
```

然后浏览器打开 `https://github.com/Thedeergod666/BetterSort/releases/tag/v0.6.28`:
1. 检查 description —— 模板里的 `## 变更` 段要不要手填
2. 检查 Assets —— 应有 `BetterSort-v0.6.28.zip` 和 `BetterSort-v0.6.28.zip.sha256`
3. **点 Publish release**

---

## 4. 故障排查

| 现象 | 原因 | 解法 |
|---|---|---|
| `dotnet build` 报 CS0006 "Metadata file ... could not be found" | `MD_DIRECTORY` 没设或路径不对 | `echo $MD_DIRECTORY` 检查;设了之后**新开终端** |
| Release build 没出 `BetterSort.dll`,只有 `BetterSort.deps.json` 等 | 忘了 `dotnet restore` | 先跑一次 `dotnet restore BetterSort.csproj` |
| `bin/` 或 `dist/` 里没有 `MuseDashMirror.dll` | `CopyLocalLockFileAssemblies` 被改掉,或 `cp` 命令漏了第二个文件 | 检查 csproj 的 `CopyLocalLockFileAssemblies=true`;dist 准备命令要 cp 两个 dll |
| `git tag` 后 push tag,CI 没跑 | tag 格式不匹配 `v[0-9]+.[0-9]+.[0-9]+*` | tag 必须是 `v0.6.28`、`v0.6.28-rc.1` 这种,不能是 `0.6.28`、`v0.6` |
| CI fail "ModVersion 不一致" | tag 和 MelonBuildInfo.cs 里的版本号对不上 | 改 [MelonBuildInfo.cs:14](../MelonBuildInfo.cs),改完 commit 再 push tag |
| `gh release upload` 报 "release not found" | CI 还没创建 draft,或者没等够 | 等几秒重试;或 `gh release view v0.6.28` 确认存在 |
| `7za` 命令不存在 | 没装 7-Zip 或没加 PATH | 见 §2.2 |
| `7za a archive.zip file.dll` 出来的是 `.7z` 不是 `.zip` | 7za 默认输出 .7z | 加 `-tzip` switch:`7za a -tzip archive.zip file.dll`(标准 `7z` 命令不需要) |
| zip 里缺 `MuseDashMirror.dll`(v0.6.35 起必须带) | 7za 命令没带第二个文件,或没 `cd dist` 就打包 | 在 dist/ 里跑 `7za a -tzip ...zip BetterSort.dll MuseDashMirror.dll` |
| Windows 上 `sha256sum` 不存在 | 没装 Git Bash 或 coreutils | 装 Git for Windows(自带);或用 PowerShell `Get-FileHash -Algorithm SHA256` |

---

## 5. 回滚 / 修正发布

### 5.1 已经 Publish,发现错了

```bash
# 1. 删掉错误的 release(保留 tag)
gh release delete v0.6.28 --yes
# 2. 重新走 §3 流程
#    改源码 → 改 MelonBuildInfo.cs → commit → 删旧 tag → 推新 tag
```

### 5.2 tag 推错了,draft 还没填东西

```bash
# 删远端 tag + 本地 tag
git push origin :refs/tags/v0.6.28
git tag -d v0.6.28
# 改完重新打 tag push
```

> ⚠ **GitHub Actions 不允许同 tag 重跑**。删了 tag 重新打是正确做法,不是 Rerun。

### 5.3 用户的 Mods/ 里有多个 MuseDashMirror.dll

v0.6.35 起发版 zip 自带 `MuseDashMirror.dll`（与 NuGet 锁版本一致，当前 3.4.2），玩家解压两个文件到 Mods/ 即可。如果玩家 Mods/ 里已有一份 MuseDashMirror.dll（其他 mod 带的）：**保留一份**即可，优先保留更新的那份；单独获取走 README "前置" 节的最新版直链。

注意一个残留风险：guide 直链指 latest，上游哪天发 4.x breaking change 时，单独走链接装了新版的玩家会 MissingMethodException——届时升 csproj 的 NuGet 版本、重新发 zip 即可（zip 内附版本永远与编译一致，主安装路径不受影响）。另一个 mod 若是 ILRepack 内嵌的（如 Euterpe），其副本在它自己的 dll 里，不占 Mods/ 文件位，互不影响。

---

## 6. CI Workflow 文件速查

| 文件 | 触发 | 干什么 |
|---|---|---|
| [.github/workflows/ci.yml](../.github/workflows/ci.yml) | push 到 main / PR | 检查 .NET 6 SDK 装好 + NuGet 包能 restore + sanity-check `MelonBuildInfo.cs` 版本号 |
| [.github/workflows/release.yml](../.github/workflows/release.yml) | push tag `vX.Y.Z` | 校验版本号一致 + 自动创建 GitHub draft release |
| [.github/RELEASE_TEMPLATE.md](../.github/RELEASE_TEMPLATE.md) | (被 release.yml 引用) | draft release 的初始描述模板,workflow 会把 `$VERSION` 替换成真实版本号 |

修改这些文件后,直接 commit 到 main 即可生效,无需额外配置。
