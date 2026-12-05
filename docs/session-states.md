# 会话状态与「完成未读」设计（DSH Remote 手机端）

> 目标读者：改 App 会话列表的人。本文只做设计（状态机 / 数据来源 / 改动点 / 验收），不含实现。
> 现状基线：App 1.8.x、relay 0.6.x（紧凑列表 `/__relay/sessions/summary`）。

## 1. 问题

现在手机端只能看到「运行中」一个状态：

- 行内徽标 `运行中`（`ArcBadge Tone=Success Dot=True`，`app/src/DshRemote.App/Views/SessionsView.axaml:134-139`）；
- 工作区选择器上的绿点（`HasRunningSessions`，`app/src/DshRemote.App/ViewModels/WorkspaceGroupViewModel.cs:60`）。

会话一旦跑完，行就退回和「从没动过」的会话完全一样的样子。而列表只在少数几个时机重建
（连接成功、手动「刷新」、从聊天页返回：`MainViewModel.BackToListAsync` → `RefreshSessionsInBackgroundAsync`，
`app/src/DshRemote.App/ViewModels/MainViewModel.cs:1436-1471`），没有轮询。

于是「我离开时 A/B/C 三个会话在跑，回来时三个都跑完了」这个场景下：

1. 列表里三个会话都变成普通行，和几十个历史会话混在一起；
2. 只有一个会话能带着 `turn/end` 的现场信息（`SessionViewModel.cs:4177-4229`），其余会话的完成时刻、成功/失败，手机端一无所知；
3. 现有的「完成」通知（`PlatformIntegration.NotifyTurnFinished`，`Services/PlatformIntegration.cs:184-192`）只对**正在打开的会话**触发，
   而且落到 `AndroidNotificationBridge.NotifyTurnFinished` 时 `sessionId: null`（`app/src/DshRemote.App.Android/Platform/AndroidNotificationBridge.cs:25-26`），
   通知 id 冲突、点按也不能直达那个会话。

结论：缺的不是「运行中」提示，而是**完成之后的痕迹**，以及**看见状态变化的时机**。

## 2. 目标与非目标

**目标**

1. 列表一屏之内区分五种状态：`运行中` / `待处理（待审批·待回答）` / `完成未读` / `失败未读` / `已读空闲`。
2. 「完成未读」可跨 App 重启保留（本机持久化）。
3. 列表头给出可点击的「K 个待查看」入口，工作区选择器同时体现「有运行」和「有未读」。
4. 状态变化能在用户看列表时被发现（前台恢复、回列表、轻轮询），不依赖用户手动刷新。
5. 点完成通知 → 直达该会话 → 自动标记已读。

**非目标**

- 不改桌面 DSH 的行为、不要求桌面升级（P1 全部是手机端改动）。
- 不做跨端「已读」同步：手机读过 ≠ 桌面读过，反之亦然（见 §9「已知行为」）。
- 不引入服务端已读存储（P3 才讨论，见 §10）。

## 3. 状态模型

### 3.1 枚举与优先级

```csharp
// app/src/DshRemote.App/ViewModels/SessionAttention.cs（新增）
public enum SessionAttentionState
{
    Idle = 0,        // 已读、空闲：无任何标记
    Running = 1,     // 运行中：绿点
    NeedsInput = 2,  // 待审批 / 待回答：橙点（可能同时 running）
    Finished = 3,    // 完成未读：紫点（Accent）
    Failed = 4       // 失败未读：红点
}
```

展示优先级（高 → 低）：`NeedsInput > Running > Failed > Finished > Idle`。

一个会话可能同时满足多个条件（例如正在运行但卡在审批上），**只渲染优先级最高的那一个**；
次级信息用文字补（`待审批 · 运行中`），不要在一行里堆两三个点。

### 3.2 判定表

| 状态 | 判定条件 | 行内视觉 | 选择器 | 来源 |
|---|---|---|---|---|
| `NeedsInput` | `InteractionHub` 里有该 sessionId 的可应答审批/问题 | 橙点 + `待审批`/`待回答` | 橙点优先 | `$events`（已有） |
| `Running` | `summary.Running == true` | 绿点 + `运行中`（沿用现徽标） | 绿点（沿用） | 紧凑列表 `running` |
| `Failed` | 未运行 且 `updatedAt > 已读水位` 且最近一次 turn 以 `reason.kind='error'` 结束 | 红点 + `失败` | 红点 | 主动会话 `turn/end`；P2 由 relay 提供 |
| `Finished` | 未运行 且 `updatedAt > 已读水位` | 紫点 + `完成` | 紫点 + 未读数 | 紧凑列表 `updatedAt` + 本地水位 |
| `Idle` | 其余 | 无标记 | 无 | — |

`NeedsInput` 与 `Running` 是「服务端事实」，`Finished/Failed` 是「相对本机已读水位的事实」，`Idle` 是兜底。

### 3.3 状态转移

```
            首见(基线=当时 updatedAt)
                     │
                     ▼
        ┌──────────► Idle ◄──────────┐
        │              │             │ 标记已读
        │  updatedAt   │ running     │ (打开会话/点通知/
        │  前进        ▼             │  turn/end 时正在看)
        │          Running ──────────┤
        │              │  running=false 且水位未更新
        │              ▼             │
        │   ┌────► Finished ──────────┤
        │   │          │             │
        └───┴──────► Failed ─────────┘
                     ▲
       任意状态 ──审批/问答到达──► NeedsInput ──应答/超时──► 回退到 running 派生的状态
```

## 4. 数据来源与判定细节

### 4.1 已读水位（核心）

DSH 没有服务端「已读」概念，手机是多个 owner 客户端之一。本机用**服务端时间水位**：

```csharp
public sealed class SessionAttentionRecord
{
    public long LastReadUpdatedAt { get; set; }   // 已读水位：服务端 updatedAt（epoch ms）
    public long LastReadSeq { get; set; }         // 可选精确水位：follow 观察到的最高 seq
    public bool LastSeenRunning { get; set; }     // 上次刷新时的 running（用于完成通知去重）
    public long LastSeenUpdatedAt { get; set; }
    public long LastTurnEndAt { get; set; }       // 最近一次 turn/end 的 time
    public string? LastTurnEndKind { get; set; }  // "completed" | "error"
    public long FirstSeenAt { get; set; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
}
```

判定函数（纯函数，单测入口）：

```csharp
public static SessionAttentionState Evaluate(
    SessionSummary summary,
    SessionAttentionRecord? record,
    bool hasPendingInteraction)
{
    if (hasPendingInteraction) return SessionAttentionState.NeedsInput;
    if (summary.Running) return SessionAttentionState.Running;
    if (record is null) return SessionAttentionState.Idle;           // 首次见到：基线即已读
    if (summary.UpdatedAt <= record.LastReadUpdatedAt) return SessionAttentionState.Idle;
    return string.Equals(record.LastTurnEndKind, "error", StringComparison.Ordinal)
           && record.LastTurnEndAt > record.LastReadUpdatedAt
        ? SessionAttentionState.Failed
        : SessionAttentionState.Finished;
}
```

要点：

- **只用服务端时间**（`SessionSummary.UpdatedAt` 是 epoch ms，见 `docs/traffic.md:47` 的示例），不掺手机时钟，避免时区/手动改时间导致全量「未读」。
- **首见基线**：没有记录的会话第一次出现时，把 `LastReadUpdatedAt` 写成当时的 `updatedAt`，即视为已读。
  否则新装/换桌面后会把几百个历史会话一次性标成未读，列表直接报废。
- **严格 `>`**：同一毫秒内的重复刷新不会自己变未读。
- `LastReadSeq` 是可选精度增强（`session/follow` 快照的 cursor / `session/state.cursor` 都有），
  用于「同一毫秒内既读又写」的极端情况；P1 可以只用水位，P2 再补 seq。

### 4.2 各状态的信号来源

| 信号 | 覆盖范围 | 成本 | 备注 |
|---|---|---|---|
| 紧凑列表 `running`/`updatedAt` | 全部会话 | 1 次请求（35.6 KB 直连 / 7.1 KB 网关 gzip） | `docs/traffic.md:55-62` |
| `turn/end`（follow） | 仅当前打开的会话 | 0（流里已有） | 能拿到 `reason.kind` → `Failed` |
| `$events` 审批/问答 | 全局 | 0（已有长连接） | `InteractionHub` 已按 sessionId 记录 |
| `session/state` 逐会话 | 单会话 | N 次 RPC | **不采用**：N 个会话比一次列表贵 |

**为什么不用 `$events` 覆盖全部**：它只承载交互（审批/问答）waterfall，没有 turn 生命周期；
`docs/protocol-v1.md:533-580` 有完整说明。

**为什么不用 `projections.asOfSeq`**：上游 `session/list` 的 projection hints 里有 `asOfSeq`
（`docs/protocol-v1.md:411-413`），但它是「投影计算到哪个 seq」，可能滞后于日志尾，且被 relay 的紧凑列表裁掉了
（`relay/src/session-summary.mjs:35-47` 的 11 个字段里没有）。用 `updatedAt` 更稳，语义也够。

### 4.3 刷新时机（这是「能看见变化」的关键）

现状：列表只在连接 / 手动刷新 / 从聊天页返回时重建。必须补三个触发点：

1. **前台恢复**：`PlatformServices.AppForegroundChanged`（已有，`app/src/DshRemote.App/Platform/PlatformServices.cs:40-69`）→ 静默刷新一次。
2. **回到列表页**：`BackToListAsync` 已有后台刷新（`MainViewModel.cs:1443`），保留。
3. **列表页轻轮询**（新增）：`Page == AppPage.Sessions && IsConnected && IsAppForeground` 时 30 s 一次；
   失败指数退避 30 → 60 → 120 s，成功即复位；离开列表页 / 进聊天 / 退后台立即停。
   进入聊天页不轮询（follow 已经在推），但要保持「正在看的会话持续标记已读」。

### 4.4 静默刷新必须「原地合并」，不能整表重建

`ApplySessionData` 现在是 `Sessions.Clear()` + 全量重建，并且会 `WorkspaceChoices.Clear()` 后重设
`SelectedWorkspaceGroup`（`MainViewModel.cs:1026-1194`）。每 30 s 走一遍会导致：滚动位置回到顶部、
选择器闪一下、用户正在点的行被换掉（`SessionListViewModel` 是不可变的投影，每次都是新对象）。

所以轮询走独立的 `ApplySessionDataQuiet`：

- 会话 id 集合与顺序**未变** → 逐行 `item.Update(summary)`（`SessionListViewModel` 改为可变：`Summary` 可替换，状态派生属性 `Raise` 一遍），只更新计数与汇总文案；
- id 集合变了（新建/归档/删除）→ 退回现有全量重建（低频，可接受）；
- 任何情况下都不重建 `SelectedWorkspaceGroup` 实例。

## 5. 持久化

新增 `<StateDirectory>/cache/attention.<desktopKey>.json.gz`（schema 1）：

```jsonc
{"version":1,"desktopKey":"…","savedAt":"2026-11-30T12:34:56Z",
 "items":{"session-abc":{"lastReadUpdatedAt":1794461102442,"lastReadSeq":392,
   "lastSeenRunning":true,"lastSeenUpdatedAt":1794461102442,
   "lastTurnEndAt":1794461102442,"lastTurnEndKind":"completed","firstSeenAt":1794400000000}}}
```

- 复用 `SessionCacheStore` 的 root / desktopKey / gzip / 原子写（tmp+rename）/ `[JsonExtensionData]` 扩展位
  （`Services/SessionCacheStore.cs:45-97`），但**独立文件**：列表缓存是服务端投影的镜像（随时可被覆盖），
  attention 是本机阅读状态，生命周期不同，不能混在一个文档里。
- 裁剪：只保留当前列表里存在的会话 + 最近 200 条；列表里已消失的 id 直接 GC。
- 归档会话不保留（归档在手机上就是隐藏，见 `MainViewModel.cs:1126-1127`）。
- 冷启动：`HydrateFromCache()` 之后紧接着 hydrate attention，先按缓存列表 + 上次状态画一屏
  （配合已有 `IsShowingCachedSessions` 的「离线副本」提示）。

## 6. UI 设计

> 完整视觉方案、草图与 XAML 落点见 **[session-states-ui.md](session-states-ui.md)**（含 before/after 效果图）。
> 这里是状态语义侧的摘要。

### 6.1 会话行

```
┌──────────────────────────────────────────────┐
│▍ 标题…                               ● 待审批 │  ← 左轨 3×26dp + 徽标槽（复用「运行中」位）
│  路径\最后两级              模型  ● 14:32     │  ← 未读时：时间前置圆点 + 状态色 + 加粗
└──────────────────────────────────────────────┘
```

四个通道全部落在既有布局里，行高 71dp 不变：

| 通道 | 承载 | 成本 |
|---|---|---|
| 左轨 3×26dp | 状态色（绿/琥珀/紫/红） | **0dp**：内边距 14 → 6+3+5，标题起点仍是 14 |
| 徽标槽 | `运行中` / `待审批` / `待回答` / `失败` | 0dp（空闲宽度为 0；今天「运行中」本来就在用） |
| 时间 | 未读：前置 6dp 圆点 + 状态色 + 加粗 | 0dp（时间本来就在右侧） |
| 标题字重 | 未读 Medium → SemiBold | 0dp |

**完成未读不占徽标**（跑完是常态，多两字会挤掉标题）；**待审批压过运行中**（等你的会话，"要你审批"比"在跑"更有信息量）；**失败给三重冗余**（左轨 + 徽标 + 时间色）。

### 6.2 列表头与选择器

- `SessionsSummary`（`MainViewModel.cs:798-813`）扩展为：
  `12 个会话 · 3 个运行中 · 2 个待查看`，其中「2 个待查看」是可点按钮 → 打开筛选。
- 工作区选择器行：现在只有一个绿点（`HasRunningSessions`）。改为 `数量 · 绿点 · 未读药丸`：
  - 有运行中 → 绿点（沿用）；
  - 有未读但无运行 → 紫药丸 + 数字；
  - 两者都有 → **并排**（绿点在前）——「有在跑」和「有没看」是两个问题，不能互相替代。
- 排序：保持宿主顺序（`workspace.SessionIds`），只做视觉强调。「未读会话置顶」尚未做——
  若要做，应在 `WorkspaceGroupViewModel.Sessions` 层重排，不改 ItemsControl 绑定，且不设开关。

### 6.3 筛选（已实现）

`ItemsControl` 的数据源已从 `SelectedWorkspaceGroup.Sessions` 换成 `MainViewModel.VisibleSessions`
（扁平、可筛选）。点「N 个待查看」进入筛选，此时列出来自**所有工作区**的未读行（按 `updatedAt` 倒序），
再点「显示全部」恢复当前工作区视图。跨工作区是实测后改的结论，理由见 §12.1。

### 6.4 不做设置开关（产品决定，2026-12-01）

列表页轮询与完成通知**默认开启，不提供设置项**。理由：

- 状态提示的价值全在"不用管它也知道发生了什么"，一个默认关闭的开关等于没做；
- 代价是有界的：轮询只在「已连接 + 列表页 + 前台」时跑，一次紧凑列表约 7 KB（网关 gzip 后
  单次实测 7,110 B，见 `docs/traffic.md:60-61`），离开列表页/进聊天/退后台立即停表；
- 通知沿用既有可见性规则（正在看的会话不发），不会比现在的审批/提问通知更吵。

因此 `SettingsViewModel` 不新增字段，`settings.json` 结构不变（见 §12 的 P1.5 状态）。

### 6.5 列表面互斥（2026-12-02）

行区域只有一种「面」，由 `MainViewModel` 的单一枚举 `SessionListSurface` 决定；XAML 绑定的是它的
三个派生布尔，因此**结构上不可能**同时出现两层（此前「空工作区提示」与「跨工作区待查看列表」各自
独立绑定，选中空工作区时两个条件同时为真，提示文字就浮在行上）：

| 条件 | 面 | 可见节点 |
|---|---|---|
| `VisibleSessions.Count > 0`，或当前工作区有已归档会话 | `Content` | ScrollViewer |
| 未开启待查看筛选，且无行、无归档 | `WorkspaceEmpty` | 「这个工作区还没有会话」 |
| 开启待查看筛选，且无行 | `UnreadEmpty` | 「没有待查看的会话」 |

规则：

- 面只由**实际渲染的行**决定，**不读取 `Page`、`IsListingSessions`**：页面切换、刷新、30 s 轮询都只能
  通过重建投影改变面，不会把旧空态重新叠到列表上；
- 待查看视图是跨工作区的，选中工作区的「已归档」区块在该视图下隐藏，两个范围不混；
- 进入筛选后最后一条未读被读掉 → 面切到 `UnreadEmpty`，由「显示全部」返回；
- `VisibleSessions` 只在 `RebuildVisibleSessions()` 中写入，因此面只有一个重算点；
- 回归测试：`app/tests/DshRemote.App.Tests/SessionListSurfaceTests.cs`（策略矩阵、空白工作区 + 待查看、
  页面切换、空筛选、退出筛选）。

## 7. 通知

### 7.1 完成通知带 sessionId（已在 P1 之前修好）

`AndroidNotificationBridge.NotifyTurnFinished(title, body, sessionId)` 现在把 `sessionId` 透传给
`AndroidNotifications.NotificationIdFor` 与 `CreateOpenAppIntent`，所以：
完成通知按会话各自成条（不再互相覆盖），点按直达该会话。
`SessionViewModel` 的 `turn/end` 分支同时补上了**失败**分支的通知（此前 error 分支提前 `return`，
失败永远收不到提醒）。

### 7.2 背景会话完成通知（P1 已实现，规则与草案略不同）

静默刷新时，若 `record.LastSeenRunning && !summary.Running` 且判定为 `Finished/Failed`，且该会话
**不在屏幕上**（`Page != Chat || CurrentSession?.SessionId != id`）→ 发一条通知，标题=会话标题，
正文=`本轮已完成，点按查看结果。`（失败时改为「本轮以错误结束」）。

- 去重：`LastSeenRunning` 在刷新时即被写成 false，同一轮只发一次；
- 只对「本机见过在跑」的会话发（`LastSeenRunning` 曾是 true），桌面自己跑的不会刷屏；
- 与审批/提问通知同一套可见性规则（`PlatformIntegration.NotifyTurnFinished` 已有前台+可见抑制）；
- 通知权限未授予时静默失败（`AndroidNotificationBridge` 已 try/catch）。

> 与草案的差异：没有做「只在 App 不在前台才发」。没有后台轮询时那样等于永不触发；照现状
> （App 在前台、但正在看别的会话）发，才是「多个会话并行」场景下有用的提醒。

### 7.3 点通知 = 已读

`PlatformServices.OnSessionOpenRequested`（已有，`PlatformIntegration.cs:82-83`）→
`MainViewModel.OpenSessionByIdAsync` → 打开成功后 `MarkRead(sessionId)`。这条链路现在就有，
补上「标记已读」这一步即可。

## 8. 实现改动点

| 文件 | 改动 | 量级 |
|---|---|---|
| `app/src/DshRemote.App/Services/SessionAttention.cs`（新增） | 枚举 + `SessionAttentionRecord` + `Evaluate`/`Observe`/`NoteTurnEnd`/`MarkRead` 纯函数 | ~180 行 |
| `app/src/DshRemote.App/Services/SessionAttentionStore.cs`（新增） | 读写 `attention.<key>.json.gz`、GC、原子写（复用 cache 工具） | ~150 行 |
| `app/src/DshRemote.App/ViewModels/SessionListViewModel.cs` | `Summary` 可变 + `Update()`；新增 `State`/`StateText`/`HasStateBadge`/`IsUnread`/`AccentBrushKey` | ~60 行 |
| `app/src/DshRemote.App/ViewModels/WorkspaceGroupViewModel.cs` | `RunningCount`/`UnreadCount`/`HasUnreadSessions`；`RefreshCounters` 带新属性 | ~30 行 |
| `app/src/DshRemote.App/ViewModels/MainViewModel.cs` | `ApplyAttention`/`MarkSessionRead`/`RefreshAttentionStates`、形状签名 + 原地合并（`BuildShapeSignature`）、30 s 轮询、前台恢复刷新、跨工作区未读筛选与计数、`TurnEnded` 订阅 | ~300 行 |
| `app/src/DshRemote.App/ViewModels/SessionViewModel.cs` | 新增 `TurnEnded` 事件（带 `turn/time/reasonKind/seq`），`turn/end` 分支触发；`NotifyTurnFinished` 补 sessionId | ~40 行 |
| `app/src/DshRemote.App/Views/SessionsView.axaml` | 行内四通道（左轨/徽标/时间点/字重）、列表头「待查看」入口、选择器未读药丸、空筛选提示 | ~90 行 |
| `app/src/DshRemote.App/Theme/AppStyles.axaml` | `Border.state-bar.*` / `Border.unread-dot` 样式（沿用 `running-dot` 写法，`AppStyles.axaml:174-183`） | ~30 行 |
| `app/src/DshRemote.App/Platform/NotificationBridge.cs` + Android 实现 | `NotifyTurnFinished` 带 `sessionId`（此前已修）；本轮补的是 `turn/end` 失败分支的通知 | 0 行（已具备） |
| `app/tests/DshRemote.App.Tests/SessionAttentionTests.cs`（新增） | 判定/基线/去重/时钟无关/GC（纯逻辑） | ~200 行 |
| `app/tests/DshRemote.App.Tests/SessionStateProjectionTests.cs`（新增） | 走 `DemoDshClient` 的整链投影：行状态/计数/`MarkRead` 后回到 `Idle` | ~150 行 |
| `app/tests/DshRemote.App.Tests/WorkspaceRunningIndicatorTests.cs` | 回归：`HasRunningSessions` 语义不变（新增 `UnreadCount` 不改旧断言） | 改动 0 行，跑通即可 |
| **可选 P2** `relay/src/session-summary.mjs` | `SUMMARY_FIELDS` 追加 `lastTurnEndAt`/`lastTurnEndKind`（`schema` 仍 1，向后兼容）；`?since=<ms>` 只回变更行 | ~80 行 |
| **可选 P2** `app/src/DshRemote.Core/Protocol/DshParsing.cs` + `Contracts.cs` | `SessionSummary` 追加两个可空字段，解析忽略缺失 | ~30 行 |

## 9. 边界与已知行为

| 场景 | 行为 | 说明 |
|---|---|---|
| 桌面 GUI 读过的会话 | 手机仍显示「完成未读」 | 已读水位是本机的；P3 才做跨端一致 |
| 手机读过的会话，桌面未读 | 桌面保持原样 | 同上，不做反向同步 |
| 首次安装 / 换桌面 | 全部历史会话记为已读 | §4.1 首见基线 |
| 子代理会话 | 不参与状态（列表本就过滤） | `Services/SessionFilter.cs:15-23` |
| 归档会话 | 不参与状态、不保留记录 | 归档即隐藏（`MainViewModel.cs:1126-1127`） |
| 上下文压缩（compaction） | `updatedAt` 前进 → 记为「完成未读」 | 合理：surface 被重写过，值得看一眼 |
| 会话被删除 | 记录 GC | 列表里不存在的 id 清理 |
| 断网 / 离线启动 | 用缓存列表 + 缓存状态渲染，显示「离线副本」 | 已有 `IsShowingCachedSessions` |
| 同一毫秒重复刷新 | 不变未读 | 严格 `>` |
| 轮询与流量 | 30 s × 7.1 KB ≈ 14 KB/min，仅列表页前台 | `docs/traffic.md:60-61`；固定开启，无设置项（§6.4） |

## 10. 备选方案与取舍

| 方案 | 结论 |
|---|---|
| A. 只加「最后活动时间」文案 | 不够：无法区分「我读过了」和「我还没读」 |
| B. 依赖 `$events` 全量推送 turn 生命周期 | 不可行：`$events` 只有审批/问答 waterfall |
| C. 桌面 relay 推「会话活动流」（宿主订阅 `turn/end` 后 WS 推送） | 最强（背景会话也能拿到精确完成时刻与失败原因），但要动宿主事件钩子 + WS 协议 + 版本兼容；列 P2/P3 |
| D. 逐会话轮询 `session/state` | N 次 RPC，比一次紧凑列表贵，且没有 `updatedAt` |
| **E. 紧凑列表 + 本机已读水位（本文）** | P1 全部手机端、零协议变更、可离线；代价是背景会话的「失败」要等 P2 |

P2 的 relay 扩展点（已具备条件）：

- `session-summary.mjs` 的 schema 明确是「additive-friendly」（`SUMMARY_FIELDS` 注释，`session-summary.mjs:19-47`），
  追加字段不改 `schema`；
- 宿主侧 `SessionEventMap` 已含 `turn/start`/`turn/end`（声明在**本机安装的 DSH** 里：
  `…\resources\app.asar\dsh\node_modules\@deepseek-ai\dsh-agent-preset-registry\lib\typert.host.js`，不是本仓库），
  relay 也已有 `ctx.on('session/created', …)` 的订阅写法（`relay/src/index.mjs:911-915`）——
  但**具体订阅点尚未在本仓库验证**，P2 开工前先确认宿主暴露的会话事件名，别按猜的写。

## 11. 验收

### 11.1 单元测试

两层，分开写：

1. **纯逻辑**（`SessionAttentionTests.cs`）：`Evaluate` / 水位 / 基线 / GC，不碰 UI、不碰网络。
2. **整链投影**（`SessionStateProjectionTests.cs`）：复用现成的测试夹具——
   `DemoDshClient`（`app/src/DshRemote.App/Services/DemoDshClient.cs`）+ `DemoPreviewCommand` 连上演示数据，
   断言 `MainViewModel.Sessions` 里各行的状态、`SessionsSummary` 文案、`WorkspaceGroupViewModel.UnreadCount`。
   照 `app/tests/DshRemote.App.Tests/WorkspaceRunningIndicatorTests.cs:49-77` 的写法（`WaitUntilAsync` +
   反射调私有方法）即可，无需真机/桌面。

需要给 `DemoDshClient` 补的场景：一个「上次在跑、现在已结束」的会话（`Running=false` 且 `updatedAt` 比首见晚），
一个「正在跑」的会话，一个「从没动过」的会话——这三条正好覆盖 `Finished` / `Running` / `Idle`。

| 用例 | 期望 |
|---|---|
| 首见会话（无记录） | `Idle`，且落盘记录的水位 = 当时 `updatedAt` |
| 运行中 + 有审批 | `NeedsInput`（优先级高于 Running） |
| 运行中 | `Running` |
| 未运行、`updatedAt` 前进 | `Finished` |
| `Finished` 后 `MarkRead` | `Idle` |
| 未运行、`updatedAt` 前进、最近 turn 失败且晚于水位 | `Failed` |
| 未运行、`updatedAt` 前进、最近 turn 失败但早于水位 | `Finished`（旧的失败不算新未读） |
| 同一 `updatedAt` 重复刷新 | 保持 `Idle` |
| 记录存在但会话已从列表消失 | GC 后不再保留 |
| 时钟：手机时间被改成 1 年前 | 判定不受影响（只用服务端 `updatedAt`） |

### 11.2 手工验收（模拟器 / 真机）

| 步骤 | 期望 |
|---|---|
| 桌面开 3 个会话同时跑 → 手机列表 | 3 行绿点 + `运行中`；列表头 `3 个运行中` |
| 保持列表页不动，等 1 个跑完（≤30 s） | 该行变紫点 + `完成`，列表头出现 `1 个待查看`；滚动位置不跳、选择器不闪 |
| 点该行打开 → 返回列表 | 紫点消失，`待查看` 计数 -1；重启 App 后仍为已读 |
| 另 1 个会话以错误结束，手机当时在聊天页 | 回列表后该行红点 + `失败` |
| 在聊天页看 A 会话时 A 跑完 | A 不产生未读（turn/end 时正在看即已读） |
| 正在看 A 会话时 B 会话跑完 | 收到一条完成通知；点按直达 B 且 B 变已读；通知不覆盖其他会话的通知 |
| 关闭网络 → 冷启动 | 用缓存列表 + 缓存状态渲染，标记「离线副本」，不误报未读 |
| 停在列表页不动 30 s | 自动刷新；滚动位置与工作区选择器不跳 |

### 11.3 回归

```powershell
pwsh -File scripts/run-tests.ps1                 # Core + App 单测
pwsh -File scripts/e2e.ps1 -SkipAndroid          # relay smoke → 单测 → Smoke 工具
pwsh -File scripts/build-apk.ps1 -Install        # 装到模拟器/真机手测
```

重点回归：会话列表虚拟化/滚动、左滑归档（`ArcSwipeActions`）、工作区切换、归档区、
`docs/traffic.md` 里记录的「冷启动先渲染缓存」路径（新增的 attention hydrate 不能拖慢首屏）。

## 12. 里程碑

| 阶段 | 内容 | 出口 | 状态 |
|---|---|---|---|
| **P1（MVP）** | 状态模型 + 水位持久化 + 行四通道 + 列表头计数 + 跨工作区「只看待查看」+ 手动/回列表/前台恢复刷新 | §11.1 全绿 + §11.2 手测 | ✅ 已实现（2026-12-01） |
| **P1.5** | 列表页 30 s 轻轮询 + 形状签名原地合并 + 完成通知（均固定开启，无开关） | 轮询无滚动跳动；通知去重 | ✅ 已实现（2026-12-01） |
| **P2** | relay `?since=` 增量 + `lastTurnEnd*` 字段 → 未打开的会话也能区分「失败」 | relay 单测 + 旧 relay 回退路径 | 待做 |
| **P3（可选）** | 跨端已读（relay 侧持久化水位，桌面 GUI 也认） | 需与 DSH 上游协商 | 暂不做 |

### 12.1 实现落点（2026-12-01）

| 关注点 | 文件 |
|---|---|
| 状态机与已读水位 | `app/src/DshRemote.App/Services/SessionAttention.cs` |
| 持久化 | `app/src/DshRemote.App/Services/SessionAttentionStore.cs`（`cache/attention.<desktopKey>.json.gz`） |
| 行投影 | `app/src/DshRemote.App/ViewModels/SessionListViewModel.cs`（`State`/`IsUnread`/`StateBadge*`/`TitleFontWeight`/`AutomationName`） |
| 编排 | `app/src/DshRemote.App/ViewModels/MainViewModel.cs`（`ApplyAttention`/`MarkSessionRead`/`RefreshAttentionStates`/`BuildShapeSignature`/`UpdateListPolling`） |
| 回合结束信号 | `app/src/DshRemote.App/ViewModels/SessionViewModel.cs`（`TurnEnded` 事件 + 失败分支通知） |
| 视图与样式 | `Views/SessionsView.axaml` + `Theme/AppStyles.axaml` |
| 测试 | `app/tests/DshRemote.App.Tests/SessionAttentionTests.cs`（11 条纯逻辑）、`SessionStateProjectionTests.cs`（6 条整链） |

两处与草案不同、已按实现更新：

1. **「待查看」是跨工作区的**。原来按当前工作区过滤/计数，实测发现跑完的会话常常在别的工作区，
   于是头部入口显示全局未读数、点击后列出**所有工作区**的未读行；选择器上的药丸仍按工作区显示。
2. **轮询用形状签名做原地合并**（`BuildShapeSignature` 比对 id 顺序 + 工作区 + 归档集合）：
   刷新时若行集合不变，只更新行内容，列表滚动位置与选择器不动；集合变了才整表重建。
