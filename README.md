<p align="center">
  <img src="workshop/preview.jpg" width="220" alt="SpireStyleRecorder" />
</p>

# 战绩与风格分析中心 (SpireStyleRecorder v2.2.2)

作者：**不祥妖精 (BuxiangYaojing)**  
适用《杀戮尖塔2》（Slay the Spire 2）：`v0.115.0`  
Steam 创意工坊页面：https://steamcommunity.com/sharedfiles/filedetails/?id=3854968441  
GitHub Releases 下载：https://github.com/khhggg1/spire-style-recorder/releases

一款面向《杀戮尖塔2》的黑曜石暗金风格**单人/多人联机战绩排行、全量历史胜率分析、分职业卡牌抓取率统计、个人打法录制与专属 AI 微调**模组。**v2.2.0 起支持中英自动双语与顶栏一键 `EN / 中文` 切换；v2.2.1 移除全部未使用的离线宿主机代码（零 P/Invoke、零 `Process`、零 `AssemblyLoadContext`、零 `Reflection.Emit`），完全符合 Mega Crit 创意工坊安全规范**。声明 `"affects_gameplay": false`，**纯只读分析、联机安全不掉同步、队友无需安装**。

---

## 核心功能

1. **本局战绩（Who-Carried 单人 / 多人实时排行）**
   - 实时统计全队每位玩家的伤害输出占比、总格挡、承伤、治疗、击杀、破盾、单回合爆发峰值、伤害来源前 5 名、每场战斗时间线、最终卡组单卡累计伤害，以及 11 项赛后称号（全场凯瑞、铜墙铁壁、护盾天使等）。
2. **总览与胜率**
   - 自动合并游戏原生 `.run` 历史存档与本模组录制记录（按种子与开局时间去重），展示总胜率、单人/联机胜率、分角色胜率、分进阶胜率与联机队友榜单。
   - 顶部支持 **「仅看原版 / 包含模组局」**、模式（全部/单人/联机）与结局（全部/胜利/失败）筛选。
3. **卡牌抓取率（按本职业 / 其他卡牌两类分开查看）**
   - 自动识别本职业专属卡池与无色/跨职业/事件等特殊卡池，在「来源」列以彩色徽章标明原职业归属；支持按角色、两类分看/单看与抓取率排序。
   - 自动扫描游戏主包、本地 `mods\` 与 Steam 创意工坊 `.pck` 内的中文 / 英文词条，历史模组角色与卡牌也能准确本地化显示。
4. **打法与运营习惯 & 中英自动双语**
   - 2×2 数据卡片对比火堆锻造/睡觉比例及睡觉平均血线、地图路线偏好、商店消费结构、战斗出牌构成与王牌单卡。
   - 自动匹配游戏语言（简体中文 / English），并支持在分析中心顶栏点击 **`EN / 中文`** 按钮即时切换界面与全套卡牌/角色/称号语言。
5. **支持 S/L 接续与自愿匿名社区统计**
   - 退出重进（S/L）自动按对局种子接续原目录步数与战绩，战斗中重打自动回滚不重复叠加。
   - 首次打开面板提供完全自愿、**默认关闭**的匿名社区统计开关，仅在原版完赛局结束时后台 Gzip 压缩上报匿名摘要（绝不上传昵称、Steam ID、好友信息或本地路径）。
6. **单人 AI 风格分析与模型微调（`tools/`）**
   - 单人局同步录制与 [SpireAdvisor](https://github.com/YuuLuo/spire-advisor) 同构的决策帧 `frames/*.bin` 与 `steps.jsonl`（联机局隔离存放，不污染单人训练样本）。
   - 配套 Python 脚本：[tools/analyze_style.py](tools/analyze_style.py)（AI 影子评分与分歧报告）、[tools/finetune_style.py](tools/finetune_style.py)（KL 正则行为克隆微调导出 `MY_<角色>-style.pt`）。

---

## 快速安装

### 方式一：Steam 创意工坊一键订阅
访问 https://steamcommunity.com/sharedfiles/filedetails/?id=3854968441 点击 **订阅**，进入游戏「设置 → Mods」启用并重启即可。

### 方式二：手动下载 Releases 压缩包
1. 从 [GitHub Releases](https://github.com/khhggg1/spire-style-recorder/releases) 下载最新的 `SpireStyleRecorder-v2.2.2-STS2-0.115.0.zip`；
2. 解压，将整个 `SpireStyleRecorder` 文件夹放到 `<杀戮尖塔2目录>\mods\` 下；
3. 启动游戏 → 设置 → Mods 启用并重启。

---

## 快捷键与配置

- **`F7`**（或主菜单右下角 / 局内顶栏按钮）：打开 / 关闭「战绩与风格分析中心」（`Esc` 或点击遮罩外关闭）
- **`F12`**：显示 / 隐藏状态浮窗（鼠标左键按住浮窗可自由拖拽并记忆坐标）
- 配置文件路径：`%LOCALAPPDATA%\SpireStyle\config.json`（更新模组不会丢失设置）
- 数据存储路径：`%LOCALAPPDATA%\SpireStyle\runs\`（单人） / `multiplayer_runs\`（联机）

---

## 从源码构建

前置依赖：
- `.NET 9 / .NET 10 SDK`
- 已安装《杀戮尖塔2》（提供 `data_sts2_windows_x86_64\sts2.dll`、`GodotSharp.dll`、`0Harmony.dll`）
- 同级目录存在 [YuuLuo/spire-advisor](https://github.com/YuuLuo/spire-advisor) 仓库（或通过 `-AdvisorRepoDir` 指定路径）

```powershell
powershell -ExecutionPolicy Bypass -File scripts\build_recorder.ps1 -Install -PackageZip
```

---

## 致谢与协议

- 本项目源码以 **MIT License** 开源（见 [LICENSE](LICENSE)）。
- 部分游戏状态扫描、合法动作抽取、二进制帧编码及原版词表修改自 [YuuLuo/spire-advisor](https://github.com/YuuLuo/spire-advisor)（MIT License）。
- 单人/联机战绩与称号设计灵感来自 [huntlol-dev/Who-Carried](https://github.com/huntlol-dev/Who-Carried)。
