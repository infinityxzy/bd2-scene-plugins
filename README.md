# BD2 Scene Plugins

English: [README.en.md](README.en.md)

Brown Dust 2（棕色尘埃2）的两个 BepInEx 5 插件，让你**不退出游戏**就能翻看同一个场景的其他版本。

| 插件 | 一句话说明 |
|---|---|
| **Variant Switcher** | 同一套骨架里切换动画：约会不同阶段、立绘差分、大厅过场变化 |
| **Mod Switcher** | 同一资源有多个 mod 时，运行时换用另一个 |

两个插件互相独立，可以只装其中一个。

---

## 安装

包内**只有两个插件的 dll**，不包含也不会覆盖 BepInEx、BrownDustX 或任何其他文件。

把 `BepInEx` 文件夹解压覆盖到游戏根目录，最终形成：

```
<游戏根目录>\BepInEx\plugins\BDXVariantProbe\BDXVariantProbe.dll
<游戏根目录>\BepInEx\plugins\BDXModSwap\BDXModSwap.dll
```

装完启动游戏即可，没有配置项。

---

# 一、Variant Switcher 使用教程

## 1. 基本操作

| 按键 | 作用 |
|---|---|
| `Ctrl + ←` | 上一个动画 / 上一个差分 |
| `Ctrl + →` | 下一个动画 / 下一个差分 |
| `Ctrl + ↑` | 下一阶段（仅约会有效） |
| `Ctrl + ↓` | 上一阶段（仅约会有效） |
| `Ctrl + Tab` | 把当前场景所有 Spine 和动画名写进日志 |
| 鼠标左键 | 立刻交还控制权，恢复游戏原本的播放 |

按键后屏幕下方会出现一条浮窗，约 1.2 秒后淡出，例如：

```
mix2_3_1  (once)   [9/52  stage 2]
```

含义：动画名 / 播放方式（循环或播放一次）/ 组内第几个 / 分组名。

## 2. 在立绘里用

立绘通常有「待机」「点击动作」「表情」几套动画，没有阶段概念。

1. 打开角色立绘
2. 反复按 `Ctrl + →`，就会按名字顺序把所有动画走一遍
3. 按过头了按 `Ctrl + ←` 退回去

浮窗会显示 `[3/24  all]` 这样的全量编号。

## 3. 在约会里用

约会的动画是分阶段的：每个阶段有一套待机、若干剧情动作、一段过渡。插件按这个结构分组：

```
idle1_…        阶段 1 的待机（排第一）
mix1_1_1       阶段 1 的动作
mix1_1_2
…
motion_1_…     阶段 1 的过渡动作（排最后）
```

- `Ctrl + →` 在**当前阶段内**往前走：`idle1` → `mix1_1_1` → `mix1_1_2` → … → `motion` → 回到 `idle1`
- `Ctrl + ↑` 跳到**下一阶段**的第一条（通常是 `idle2`）
- `Ctrl + ↓` 回到上一阶段的第一条

浮窗示例：

```
idle2_All  (loop)   [1/52  stage 2]
mix2_1_1   (once)   [2/52  stage 2]
```

> 只有骨架里存在 `mix1`、`mix2` 这类编号动作时才会分阶段；其他场景一律当“不分阶段”处理，`Ctrl + ↑/↓` 会提示 `Not a dating scene`。

## 4. 在大厅里用

大厅播放的过场如果是同一套骨架的多个版本，可以直接 `Ctrl + ←/→` 切换。

**大厅的切换会被记住**：选择的动画写入 `BepInEx\BDXVariantProbe.state.txt`，下次进大厅、同一张壁纸加载时会自动应用。

约会和立绘的切换**不保存**，退出即恢复。想清空大厅记录，直接删除该文件。

## 5. 浮窗不出现 / 没反应

按 `Ctrl + Tab`，然后查看：

```
BepInEx\LogOutput.log
```

里面会列出当前场景所有 Spine、它们的路径、动画名，以及插件选中的是哪一个。把这部分贴出来即可定位问题。

滚动日志 `BepInEx\BDXVariantProbe.log` 只保留最近 10 条切换记录，例如：

```
19:40:12  .../SkeletonGraphic -> mix1_8_2  (once)   [9/52  stage 1]
```

---

# 二、Mod Switcher 使用教程

> 本插件**配合 [BD2Mod Manager](https://github.com/ZedDing6/BD2ModManager) 使用**。
> 管理器负责看冲突、启停 mod、整理目录；本插件负责在游戏运行中把另一个 mod 换上来。管理器里标为「重复 / 冲突」的 mod，就是这里可以切换的对象。

## 1. 前提

- 启用的 mod 在 `BepInEx\plugins\BrownDustX\mods\`
- 未启用的 mod 在 `BepInEx\plugins\BrownDustX\mods_disabled\`
- 插件按 **`.modfile` 的名字**判断 mod 替换的是哪个资源（与 BrownDustX 的规则一致），所以素材文件名和 modfile 名不同的 mod 也能正确归类

## 2. 基本操作

| 按键 | 作用 |
|---|---|
| `Ctrl + Shift + ↓` | 换成下一个 mod |
| `Ctrl + Shift + ↑` | 换成上一个 mod |
| `Ctrl + Shift + Tab` | 把当前资源的候选列表、全部冲突列表写进日志 |

浮窗示例：

```
char061392  ->  Dalvi达非蝶梦 立绘   (1/2)
```

含义：资源名 → 现在启用的文件夹 / 第几个（共几个）。

## 3. 完整流程

1. 在游戏里停在你要看的内容上（立绘、过场动画、约会、大厅都行）
2. 按 `Ctrl + Shift + ↓`
3. 插件会依次做：
   - 找出所有提供同一资源的 mod
   - 把当前启用的移进 `mods_disabled`，把选中的移进 `mods`
   - 清掉 BrownDustX 的内部缓存、重新注册、重建骨架数据（尽力当场刷新）
   - 记住这次选择
4. 看浮窗确认切换到了哪个文件夹

**如果画面没有立刻变化**：退出当前界面再进一次即可。热刷新依赖 BrownDustX 内部接口，不保证每次都能成功，但文件移动和记忆一定生效。

## 4. 记忆与黑名单

```
BepInEx\BDXModSwap.state.txt        资源名 <TAB> 选中的文件夹名
BepInEx\BDXModSwap.blocklist.txt    每行一个文件夹名，永不参与自动切换
BepInEx\BDXModSwap.log              最近 10 次操作
```

状态文件让插件在下次启动时自动把选中的 mod 放回 `mods`。

如果某个 mod 被错误配对（例如作者把素材按别的资源名打包），把它的**文件夹名**写进 blocklist 即可，它就不会再被移进 `mods`。

## 5. 注意

- 只处理 `mods` / `mods_disabled` 下的**一级文件夹**；内部嵌套的子目录会被递归扫描，但移动单位是外层文件夹
- 同一资源同时启用多个 mod 时，切换会顺手把多余的移回 `mods_disabled`
- 首次扫描索引在游戏启动时完成，之后新增的 mod 需要重启游戏才会进索引

---

## 附：自行编译

需要 Windows 自带的 `csc.exe` 和游戏目录里的程序集。双击 `build.cmd` 按提示输入游戏根目录即可，产物输出到 `dist\`。

---

## 免责声明

- 不包含任何游戏资源、角色素材或 mod 内容
- 会移动你的 mod 文件夹，使用前建议自行备份 `mods` 目录；因使用本工具造成的损失由使用者自行承担
- 请遵守游戏服务条款与当地法律

## 许可

MIT
