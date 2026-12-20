# SendGameStatusPlugin

将育成回合状态转换为供本机 AI 程序读取的 JSON 文件。当前处理 L'Arc、U.A.F.、大丰食祭、机械、传说、无人岛、温泉、拉面和骏大祭剧本，状态内容包括回合、基础属性、体力、干劲、技能点、支援卡与训练分布，以及对应剧本的附加数据。

## 输入与输出

插件读取 UmamusumeResponseAnalyzer 捕获的育成响应，并依赖 EventLoggerPlugin 提供回合记录。只在响应包含可用的育成主页状态时输出；待处理事件、比赛中间状态和重复回合等情况由各剧本分析器决定是否输出。

JSON 写入 `PluginData/SendGameStatusPlugin/`。`thisTurn.json` 保存最近一次状态，`game<育成ID>_turn<回合>.json` 保存首次输出。同一育成、同一回合的后续输出依次添加 `_2`、`_3` 等序号。回合从 `0` 开始，插件重启后跳过已有文件。文件通过临时文件替换方式写入，连续 10 次写入失败时抛出 `IOException`。

通用段的 `properGround`、`properDistance`、`properStyle` 分别按草/泥、短/英/中/长、逃/先/差/追输出游戏适性原值。

**台服无人岛**使用 `baseGame.scenarioId=11`、`pioneer.version=1`。每个稳定行动点输出 `stage=train`。建设规划点输出 `stage=plan`，T3 在当日行动前，T12、24、36、48 在当日行动和评价会之后。待处理事件、比赛中间态、终局不写决策帧。文件名和 `baseGame.turn` 从 0 开始，`pioneer` 内的游戏回合均从 1 开始。

- `chara_info` 保留展示值、原始适性、技能、卡槽、突破与经验。支援卡仅保留育成字段。`home_info` 包含主页指令、站位、灵感和训练增量，另从同一份台服响应补读宿主 DTO 未收录的 `level` 与 `disable_command_id_array`。`race_condition_array` 只保留节目号。`pioneer_data_set` 提供设施、建设计划、发展 Pt、评价、PJ、海之家与岛训数据。
- `history` 按已经观测的响应累计。普通训练成功数见 `train_click_counts`，普通和合宿五训成功前的站位与牵绊见 `trains`。另含技能开销、赛果、塔克剧情与选择、当日和次日擅长率、岛训券。合宿沿用入营前库存，T73 起失效。目标赛对当日效果的限制由消费端结合赛程判断。
- 外出请求给出指令组，服务端返回具体的外出结果。插件核对行动前主页上的组及可用状态，排除训练结果。训练和岛训仍逐项核对具体指令号。只有行动前主页及响应足以确认的休息、保健室、已知的单个非塔克剧情和有赛果的报名可以不依赖请求。
- 同一请求的重发只处理一次。重启后仅从同一决策点的完整 `thisTurn.json` 恢复，核对局号、回合、阶段、育成马和卡组。读档时另核对技能点与粉丝。若重启后直接行动，按请求回合核对可用指令，普通指令核对行动前体力，岛训核对库存和主页限制，报名核对节目号，再用原站位和牵绊结算。仅恢复无人岛的决策历史，终局的动作列表仍只覆盖本次进程。
- 中途接入、跨日丢失行动或缺少关键事件时，`history.complete=false`，`history.incomplete_reason` 标明首个缺失的回合与原因。旧帧可省略原因。消费端应拒绝依赖未知历史的建议。

拉面剧本使用 `scenarioId=14`。`baseGame.source` 区分 `load`、`command`、`event` 和 `special`；命令响应的 `playing_state >= 10` 记为 `special`，中间命令状态跳过输出。RamenScenarioAnalyzer 可用时读取其进程内快照补充地区、诀窍基础增量与检查点分数，快照缺失不阻止输出。`last_ramen=-1` 表示尚未品尝。

骏大祭剧本使用 `scenarioId=15`，剧本段名为 `festa`。字段尽量原样转发协议，换算留给 matsuri：`acts`（演目 `act_type`/`gauge`/`level`/`need_act_gauge`、教诲 `advice_id` 与转成 `fusion_advice_id`）、`maxActLevel`、`campRemain`、`checkPoints`（`result_type` 原值）、`persons`（担当名单：`target_id` + `actType` + `origin`，`origin` 取 `card`/`friend`/`guest`/`yayoi`/`reporter`；`target_id` 已换算到与 `personDistribution` 相同的编号空间，只发有演目归属的成员（`actType > 0`）。演目归属只有这里能表达，故不进 `baseGame`）、`kensan`（逐训练位追加稽古标记）、`assistSupportLeft`（状态 47 存在时为 `1`，否则 `0`；语义仅为「有无」，**不是剩余次数**——协议不给次数，插件侧也不维护计数器，需要次数时由消费端自行累计）与 `fatigueRecovery`（状态 45）。`trainLevelTotal` 是 5 个训练位的等级（按 速/耐/力/根/智 排序）。只有 `load` / `command` 帧的协议值可信（load 是整局快照，数据更全）：当帧有基础训练项就用当帧值并更新基准，拿不到（合宿期、终盘只能稽古）就用最近一次观测值补齐；事件帧与结算帧（`source=event`/`special`）整组置 0，因为协议在那类响应里把基础项 `level` 填成默认 1、不可信。逐位 `0` 表示整局尚无观测值。稽古 5101–5105 的 `level` 恒为 1、是稽古自身等级，不参与训练位计算。`baseGame.trainLevelCount` 则存 EventLogger 累计的**成功普通训练次数**——两笔账必须分开，否则会把「离下一级还差 4 次」判错。

通用段的 `baseGame.training` 给出本回合各训练指令的游戏侧数值，是**协议算好的最终结果**，供 AI 端与自己算的比对：key 为指令 id（`101`–`106`、`601`–`605` 转成、`5101`–`5105` 稽古等剧本专属 id 原样保留，映射交给消费方），每项含 `failureRate` 与 `lower`/`upper` 两个 **7 项定长数组**，顺序与剧本 `training.normal` 基础值一致：速 / 耐 / 力 / 根 / 智 / 技能点 / 体力（负数为消耗）。`lower` 取 `home_info.command_info_array`（游戏里的下层），`upper` 取 `festa_data_set.command_info_array`（剧本加成，游戏里的上层），逐项相加即总增量。数值为协议原值，**未做 1200 衰减**（与 `fiveStatus` 同口径）。只列 `command_type == 1 && is_enable == 1` 的指令，不可训练回合为空对象 `{}`；该字段目前仅骏大祭填充，其余剧本为 `null` 不输出。

骏大祭的帧依赖 FestaScenarioAnalyzer 的进程内快照（`FestaScenarioState.Snapshot`）：快照的 `CharaId`/`Turn` 与当前响应不一致时整帧跳过，不发出拼接错乱的帧；`change_short_cut`、`finish_claw_crane` 不带 `home_info`，不注册。`personDistribution` 与 `lockedTrainingId` 对骏大祭不可信（`ToTrainIndex` 没有稽古指令 5101–5105），改以快照的训练位参与者重建、锁定位置写 `-1`。人头沿用 BaseGame 的既有约定（卡位 1–6 → 0–5、理事长 102 → 6、记者 103 → 7），**只有 NPC（≥1000）写协议原始 id**，不再压成 `8`，否则身份会丢；每个训练位最多 5 人，超出截断。`baseGame.persons[i].charaId` 由支援卡表补真实角色 id（NPC 的 `target_id` 本身即角色 id）；`festa.persons` 沿用同一套人头编号（卡位 0–5、理事长 6、记者 7、NPC 原始 id），不带 charaId，可以直接用分布里的值来查。

终局帧：育成结束（`chara_info.state` 为 2 或 3、且无待处理事件）时，另外单独写一份 `game<育成ID>_finalScore.json`（扁平结构，**不写** `thisTurn.json`，同一育成只写第一份）。判据与端点用通用 `single_mode*/check_event`、`single_mode*/load` 注册，全剧本共用。`game<育成ID>_final.json` 是记录器把该帧原文归档进局包时另起的名字，两者不是同一份文件。

终局帧在原有终局字段之外，顶层增加两个字段：

- `actionSchemaVersion`：动作段结构版本，当前为 `1`。消费端靠它区分带采集的新帧与历史老帧；历史局包无此字段时读不到动作应回退到状态差推断，不能当作「玩家没动作」。
- `actions` 是玩家实际动作序列，即使为空也输出 `[]`。通用请求为 `exec_command` / `check_event` / `race_entry`。无人岛另记 `shima_training_exec` 和 `planning`，后者携带按 `priority` 排序的 `planning_info_array`。按请求到达顺序累积，正常终局时一次性落盘。

`actions[]` 元素为 `turn`（**0 基**，`= current_turn - 1`，与 `game<育成ID>_turn<回合>.json` 同口径）、`endpoint`（端点尾段短名）加上请求 `xxx_request_common` 的全部 public 字段按协议原名（snake_case）展平，例如 `command_type` / `command_id` / `event_id` / `choice_number` / `program_id`；`current_turn` 已由 `turn` 承载，不重复落盘。只记协议原值，**不做语义分类**（`command_type` 取值表待真机采样后再定）。`RequestId` 只用作进程内去重键，不写入 JSON。`actions` 的语义是「本次插件进程内捕获到的动作序列」：中途加载或断线重连的前半局天然缺失，消费方不得把某回合没有动作解读成玩家没操作。终局帧只写第一份，之后结算画面的请求不再记入。

### 单选项自动事件过滤

`check_event` 请求里的 `choice_number=0` 有两种含义：玩家在多选项里主动选了第 0 项，或该事件只有一个选项、客户端自动确认。请求侧只有 `event_id / choice_number`，**无法区分**，因此不能按 `choice_number == 0` 硬过滤（真机 game6310 里 `10002` 出现过 `{0,1,2}`、`10000` 出现过 `{0,1}`，它们的 0 是真实选择）。

插件从响应侧 `unchecked_event_array[].event_contents_info.choice_array.Length` 收集 `event_id → 选项数`，整局按 `event_id` 取**最大值**（某个 ID 只要见过一次多选项，就永不判成自动事件）；终局 `TakeSnapshot()` 时丢弃「见过的最大选项数 ≤ 1」的 `check_event`。`choice_array` 为 null（协议没给）的 `event_id` 一律**保留**——宁可漏过滤，也不误删真实选择。切局与取快照时清空观察表。

观察来源为四个通用响应：`check_event` / `load`（现有终局判据注册里顺带取）以及新增的 `exec_command` / `continue` 两个 wildcard 注册（覆盖「指令或赛程之后弹出一串事件」的串首）。新增注册只喂内存观察表，**不写任何文件、不动 `TurnSequence`、不进决策链路**；各剧本响应的 `unchecked_event_array` 层级一致，通用 DTO 对剧本专属的 `*_data_set` 字段由 `GallopMessagePackFormatter` 跳过未知 key，可安全复用。

⚠️ **待真机验证**：判定前提是「单选项自动事件确实出现在 `unchecked_event_array` 里」。第一局请对比 `actions` 中 `check_event` 的条数（game6310 改版前为 193 条，其中 160 条 `choice_number=0`、97 个 `event_id` 整局恒为 0）。若过滤后仍接近 193，说明自动事件不进该列表，需换判定源（按 `event_id` 查静态事件表，或退到带误删风险的启发式），**不要**改成按 `choice_number` 硬过滤。

两个 Rust 消费端的终局帧结构没有 `deny_unknown_fields`，这两个顶层字段会被 serde 静默忽略；记录器以**原文**落盘 `game<育成ID>_final.json` 并打包，因此动作数据自动进入局包，未来复盘直接从顶层读 `actions`。`umaai-rs-ref` 的 `on_final` 目前只接纳 `scenarioId=14`，其他剧本的帧仍留在插件目录，是否放宽属消费端调整范围。

消费端已同步白名单（引擎 `35ba2d5`，认 `game<育成ID>_finalScore.json`）；本插件现在也自行打包，不再依赖外部记录器。

### 复盘数据面（2026-11-14）

- **终局帧新增 `review` 子对象**：`schema / startTurn / endTurn / midEntry / frameCount / missingTurns / firstCapturedAt / lastCapturedAt / loads / pluginVersion / ai`。终局时枚举本局回合帧派生，不单独成文件。
- **AI 在场标记**：读取同目录的 `game<育成ID>_ai-decision.json`（由 `matsuri-cli online` 在 T77 帧写入，只含最终状态：`firstTurn / lastTurn / expected / rank / mode`），存在则写入 `review.ai`；不存在表示“无 AI 标记”。
- **局包**：三种局边界都打包 `game<育成ID>.zip`（与帧同目录、**扁平**，不建 `records/`；条目 = 本局回合帧 + 终局帧 + ai-decision + `pack.json`，**不含** `thisTurn.json`）。已完整归档的局不重打；旧 `records/game<id>.zip` 只读兼容。
- **局边界**：判定只看局号（`single_mode_chara_id`）是否变化——①正常结束（`state` 为 2/3 且无待选事件）→ `complete:true` / `reason:"normal_end"`；②切局（观测到新的育成 ID）→ 上一局 `complete:false` / `reason:"switched"`；③启动遗留（上一进程留下散帧、且首个活动局不是它）→ `complete:false` / `reason:"stale"`。同一局再次出现＝继续录、不打包；插件退出 / 卸载不打包。
- **包内 `game<id>_pack.json`**：`schema / charaId / complete / reason / hasFinalFrame / merged / startTurn / endTurn / midEntry / frameCount / entryCount / missingTurns / firstCapturedAt / lastCapturedAt / packedAt / loads / pluginVersion / ai`，回合相关字段按包内实际帧名重算。正常结束的终局帧 `review` 与它同源（省掉 `packedAt / entryCount / merged` 这类打包期字段）。旧包不完整、同一局之后正常打完时并入重建（合并前校验育成 ID）；历史包没有 `pack.json` 视为完整，不重打。
- **清理**：打包成功后删除本局 `game<育成ID>_turn*.json` 与 `ai-decision`，保留 `thisTurn.json` 与终局帧（引擎 `FileChannel` 只消费这两个）；不完整的局同样清理（那一局已经不会再写帧了）。
- **兼容**：Rust 消费端终局帧结构没有 `deny_unknown_fields`，`review` 段会被旧消费端静默忽略。

插件没有可配置项，也不连接、检测或启动 AI 进程。AI 未运行或未读取这些文件时，插件仍会生成 JSON，但不会产生 AI 计算或回传结果。

## 构建

仓库通过 NuGet 包引用 Host API，通过 Git submodule 固定 EventLoggerPlugin、RamenScenarioAnalyzer 与 FestaScenarioAnalyzer 源码。克隆后在仓库根执行：

```powershell
git -c core.longpaths=true submodule update --init --recursive
dotnet build .\SendGameStatusPlugin.csproj -c Release -m:1 -p:RuntimeIdentifier=win-x64 -p:SelfContained=false -p:PlatformTarget=AnyCPU -p:DeployUraPluginToLocalAppDataOnBuild=false
```

如果锁定的 EventLoggerPlugin 源码不可用，先初始化另外两个分析器子模块。将支持 `EventLogger.CurrentRun` 和 `LastRun` 的发行包解压，以上述构建命令追加 `-p:EventLoggerPluginPath=相对或绝对路径/EventLoggerPlugin.dll`。运行时需同时安装对应发行包。仅凭版本号无法区分是否有这两个接口，已验证 UmaSimData 的 2026.11.20 发行包搭配 URA SDK 2026.12.4。

## 验证与发布

在 Windows 仓库根执行 `act workflow_dispatch --artifact-server-path "$env:TEMP/ura-act-artifacts"`。本地与 GitHub 使用同一份 workflow；版本 tag 触发 GitHub Release 发布。环境要求、共用 workflow 本地映射和发布规则见 [URA plugin workflows](https://github.com/URA-Plugins/.github/blob/v1/README.md)。
