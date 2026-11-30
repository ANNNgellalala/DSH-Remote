# 审批 / 提问的会话归属与全局待处理入口（设计）

> 状态：**P0–P2 已实施（2026-12-01）**。实现记录与验证见 §15。
> 目标读者：改 `DshRemote.App` 交互层的人。
> 基线：App 1.8.6(46)、relay 0.7.x、`$events` waterfall（`agentId` = sessionId）。
> 相关：[docs/protocol-v1.md](protocol-v1.md) §5、[docs/session-states.md](session-states.md)（`NeedsInput`）、
> [docs/auto-approve.md](auto-approve.md)。

---

## 0. 一句话

审批/提问本来就是**按会话**产生的（`$events` 的 `agentId` 就是 sessionId），但手机端把它们当成
**全局唯一弹窗**渲染：用户停在会话 A，会话 B 的审批卡会直接画在 A 的输入框上方，卡片上又没有
任何会话标识。方案是**把交互重新绑定到它所属的会话**，并补一个**跨会话的「待处理」入口**：

- 聊天页只画**本会话**的卡；
- 其他会话的请求只出现一条「其他会话有 N 个待处理」窄条，不画允许/拒绝按钮；
- 会话列表页提供统一「待处理」收件箱，审批可就地处理、提问一键跳转；
- 通知标题/正文带会话名，点按直达所属会话（子代理则到父会话）。

---

## 1. 现象与复现

**复现（模拟器即可，用 Demo 数据）**

1. 桌面（或 `DemoPreviewCommand`）开两个会话 A、B；
2. 在 A 里发一条会触发审批的消息（Demo：正文含 `approval`），等审批卡出现；
3. 手机返回到列表，再打开 **B**；
4. 观察：A 的「需要审批 · pwsh / 允许一次 / 拒绝」卡出现在 **B** 的输入框上方；卡片只有工具名和
   理由，没有会话名；B 顶部 notice 也只写「「pwsh」需要审批」。

**期望**：B 里不应出现 A 的审批卡；应出现「会话 A 有 1 个待审批」的窄条；列表页能看到并处理。

**反向同样成立**：A 有待审批时从 A 切到 B，卡片会「跟着」到 B——这正是当前
`ActiveApproval` 的兜底行为。

---

## 2. 根因（代码级证据）

| # | 事实 | 位置 |
|---|---|---|
| 1 | `ActiveApproval` / `ActiveQuestion` 在本会话没有匹配项时**兜底返回任意会话的第一个**，这是「在任意会话弹出」的直接原因 | `app/src/DshRemote.App/ViewModels/InteractionHub.cs:60-76`（`?? matches.FirstOrDefault()`） |
| 2 | `ActiveSessionId` 为空时 `MatchesActiveSession` 对一切返回 true，进一步放大兜底 | `InteractionHub.cs:403-405` |
| 3 | 卡片不渲染会话身份：VM 里有 `SessionId`，XAML 只画工具名/理由/问题，没有标题、没有「来自哪个会话」 | `InteractionViewModels.cs:116,374`；`Views/ChatView.axaml:611-710` |
| 4 | 到达提示同样不带会话名，且显示在**当前**会话的 notice 区 | `InteractionHub.cs:310,325`；`ChatView.axaml:122-124` |
| 5 | 非聊天页没有任何待处理入口：`HasPendingInteractions` / `PendingInteractionText` 已存在，但全仓没有 View 绑定它们 | `MainViewModel.cs:543-545`；`Views/MainView.axaml`（无相关节点） |
| 6 | 通知与页面不一致：通知已带 `sessionId` 且点按能直达会话，页面内却画错会话 | `PlatformIntegration.cs:164-182`；`AndroidNotificationBridge.cs:19-23,47` |
| 7 | 子代理会话在手机上不可打开：列表过滤 subagent，relay 紧凑列表默认也隐藏；一旦审批来自子代理，画错会话后连「跳过去看」都做不到 | `Services/SessionFilter.cs:15-23`；`relay/src/session-summary.mjs:129-133`；`MainViewModel.OpenSessionByIdAsync`（找不到时报「子代理会话」） |
| 8 | 本地超时把仍在等待的请求提前判死（审批 2 min、提问 5 min），与宿主 `expiresAt` 无关 | `InteractionViewModels.cs:124-125,378` |
| 9 | 桌面先应答时，Core 收到 `cancel` 只在内部移除 pending，**没有通知 UI**；已创建的卡片要等本地超时（2/5 min）或当前会话 `turn/end` 才消失 | `DshClient.Interactions.cs:342-352`；`InteractionHub.cs:330-369` |

**结论**：不是 `$events` 缺字段，也不是 relay/网关的问题——`agentId` 全程都在（`docs/protocol-v1.md:566`
明确「`agentId` 就是 sessionId」），**只是 UI 层把它丢了**。

---

## 3. 目标与非目标

**目标**

1. 任何界面都**不会**把会话 X 的请求画成会话 Y 的。
2. 请求出现在任何位置时，**会话身份可见**：标题 +「当前会话 / 其他会话 / 子代理会话 / 未知会话」徽标
   + 一键跳转。
3. 不在聊天页（列表、设置、桌面页）也能看到并处理待处理请求。
4. 保持「先答者胜」、桌面并发、自动审批、重连重放的语义不变。
5. **纯客户端改动**：不改 relay、不改 DSH 协议；旧 relay / 旧 DSH 仍可用。

**非目标**

- 不做跨端「已处理」同步（见 `docs/session-states.md` P3）。
- 不改桌面 GUI 的审批展示，不做桌面/手机的合并弹窗。
- 不做系统推送；通知仍由 `$events` 触发。
- 不做审批全文 diff / 风险评分。

---

## 4. 设计原则

1. **归属先于展示**：先解析 `agentId` → 会话上下文，再决定画在哪；解析不出来就按「未知会话」画，
   不猜、不兜底。
2. **阻塞 ≠ 抢焦点**：审批会阻塞 Agent，但不该把用户从正在看的会话里拽走；用窄条/徽标/通知提示，
   跳转由用户触发（只有点通知才直接跳）。
3. **就地回答要有上下文**：本会话卡片保留全部按钮；其他会话在聊天页只给「查看」；列表页收件箱可对
   审批就地允许/拒绝（标题+工具+理由已足够），提问必须进会话回答。

---

## 5. 方案总览

```
$events waterfall（agentId = sessionId）
        │
        ▼
DshClient.AddPending ──► InteractionHub
                          ├─ SessionContextResolver（会话表 + 按需 detail）
                          ├─ per-session index（approval / question）
                          ├─ PendingChanged 事件
                          ├─ ApprovalFor(sessionId) / QuestionFor(sessionId)   ← 不再兜底
                          ├─ PendingElsewhereCount(sessionId)
                          └─ PendingGroups（收件箱）
        ┌─────────────────┼──────────────────┬────────────────────┐
        ▼                 ▼                  ▼                    ▼
 ChatView 本会话卡片   ChatView 跨会话窄条   SessionsView 收件箱   通知（带会话名）
```

| 界面 | 显示什么 |
|---|---|
| 聊天页 | 本会话：底部完整卡片（允许/拒绝、提交回答）；其他会话：窄条「其他会话有 N 个待处理」+「查看」，**无按钮** |
| 会话列表 | 每个会话行：`待审批/待回答` 徽标；顶部：跨会话「待处理」收件箱（可跨工作区），审批可就地处理 |
| 通知 | 标题/正文带会话名，点按直达；前台且正在看该会话 → 不发 |

---

## 6. 数据模型与 API

### 6.1 会话上下文

```csharp
// app/src/DshRemote.App/ViewModels/InteractionSessionInfo.cs（新增）
public sealed record InteractionSessionInfo(
    string OwnerSessionId,      // waterfall 的 agentId（真正产生请求的会话/子代理）
    string DisplaySessionId,    // 最近的可打开祖先；等于 Owner 时就是自己
    string Title,               // 会话标题；缺失时 "会话 ab12cd"
    string? ParentSessionId,
    bool IsSubagent,            // Owner != Display
    bool IsOpenable,            // 列表里能找到 Display
    string? WorkspaceTitle);
```

**解析规则（按顺序）**

1. `OwnerSessionId` 在会话表里 → `Display = Owner`，标题取 `SessionSummary.Title`。
2. 不在 → 若 `ParentSessionId` 可解析，沿父链上溯（≤8 层，与 auto-approve 的父链上限一致），
   取第一个**可见**（`!SessionFilter.IsSubagent`）的祖先作为 `Display`，`IsSubagent=true`。
3. 仍解析不出 → `Display = Owner`、`Title = "会话 " + 短 id`、`IsOpenable=false`，徽标「未知会话」。
4. 子代理请求**归到父会话显示**，带「子代理会话」徽标（理由见 §8.2）。

**会话表从哪来**

- `MainViewModel.ApplySessionData` 现在把 subagent 行丢掉、只留 id 集合（`MainViewModel.cs:1030-1046`）。
  改为在过滤**之前**建 `_allSessionsById`（`SessionSummary`，含 subagent），每次列表刷新后调用
  `_hub.UpdateSessionCatalog(map, workspaceTitles)`；冷启动 `HydrateFromCache` 后也灌一次。
- 紧凑列表端点默认隐藏 subagent（`session-summary.mjs:129-133`），所以表里可能没有子代理；首次遇到
  未知 id 时按需解析一次（§6.4）。
- **连接顺序**：`ConnectAsync` 先 `_hub.Attach`（`MainViewModel.cs:884-887`）再 `LoadSessionsAsync`
  （`:899`），所以请求可能先于会话表到达——先按「未知会话」渲染，表到了再 `PendingChanged` 重画。

### 6.2 Hub API（替换现有兜底）

```csharp
public ApprovalViewModel? ApprovalFor(string? sessionId);   // 仅精确匹配 DisplaySessionId；无则 null
public QuestionViewModel?  QuestionFor(string? sessionId);
public int PendingCountFor(string? sessionId);
public int PendingElsewhereCount(string? sessionId);
public ObservableCollection<PendingSessionGroup> PendingGroups { get; }  // 收件箱，N 小，整体重建
public event EventHandler? PendingChanged;
public void UpdateSessionCatalog(
    IReadOnlyDictionary<string, SessionSummary> all,
    IReadOnlyDictionary<string, string?> workspaceTitleBySession);
```

- **删除** `ActiveApproval` / `ActiveQuestion`，避免后续代码再引用兜底语义。
- `ActiveSessionId` 只保留给「通知可见性判断」和「其他会话计数」，不再参与卡片选择。
- 所有 `PendingChanged` 统一 **Post 到 UI 线程**（`$events` pump 在后台线程，尤其 `cancel` 分支
  `DshClient.Interactions.cs:342-352` 目前不经过 UI 线程）。
- **新增取消通知**：`IInteractionClient` 增加 `event EventHandler<string>? InteractionCancelled`
  （`requestId`），在 `case "cancel"` 里触发；Hub 订阅后（同样 Post 到 UI 线程）立即从卡片/收件箱
  移除并短暂显示「已在桌面处理」。否则桌面先应答的请求会继续在手机上停留到本地超时。

`PendingSessionGroup`：

```csharp
public sealed class PendingSessionGroup
{
    public InteractionSessionInfo Session { get; }
    public IReadOnlyList<ApprovalViewModel> Approvals { get; } // FIFO
    public IReadOnlyList<QuestionViewModel> Questions { get; }  // FIFO
    public int Count { get; }
    public DateTimeOffset FirstReceivedAt { get; }
}
```

排序：`FirstReceivedAt` 升序（先到先处理）；同会话内 approval 先于 question。

### 6.3 ViewModel 增量

`ApprovalViewModel` / `QuestionViewModel` 增加：

```csharp
public InteractionSessionInfo Session { get; }
public string SessionTitle => Session.Title;
public string SessionSourceText => Session.IsSubagent ? "子代理会话"
                               : Session.IsOpenable ? "其他会话" : "未知会话";
public ICommand OpenSessionCommand { get; }   // → MainViewModel.OpenSessionByIdAsync(DisplaySessionId)
```

- 卡片头固定渲染 `SessionTitle` + 来源徽标；来源徽标由页面结合当前会话判断：
  `DisplaySessionId == 当前会话` → 「当前会话」，否则用 `SessionSourceText`。
  这样本会话卡片也有标题（截图/录屏可辨认），其他会话卡片一眼能看出归属。
- 通知正文与收件箱复用 `SessionTitle`。

### 6.4 未知会话的按需解析（P2）

- Core 新增 `Task<SessionSummary?> GetSessionSummaryAsync(string sessionId)`：
  `GET /__relay/sessions/summary?sessionId=<id>`（relay ≥0.6，`relay/src/proxy.mjs:770-785`）。
  detail 返回上游**原始** item（未 trim），Core 只取 `sessionId` / `parentSessionId` / `origin` / 标题
  （`title`，回退 `projections.values.title`），解析失败返回 null。
- Hub 对同一 id 只解析一次；失败缓存 60 s；解析中先用「未知会话」渲染，成功后
  `UpdateSessionCatalog` + `PendingChanged` 重画。
- 旧 relay（404/无该路由）→ 永久按未知会话处理；**不影响回答**（`$events/result` 只认 requestId）。

---

## 7. UI 规格

### 7.1 聊天页（ChatView）

**本会话有请求**：沿用底部卡片（`ChatView.axaml:611-710`），但：

- 卡片头：`会话标题` + `当前会话` 徽标；
- 同会话多个请求：只画队首 + 「还有 N 个待处理」；
- 优先级：approval 先于 question，同类 FIFO。

**本会话无、其他会话有**：不画卡片，画一条持久窄条（放在现有 notice-bar 位置，
`ChatView.axaml:122-124` 附近）：

```
其他会话有 2 个待处理 · 「会话 B」待审批 pwsh            [查看]
```

- 1 个 → 点「查看」直达该会话；多个 → 打开列表页并展开收件箱；
- **没有**允许/拒绝按钮（避免脱离上下文误答）；
- 本会话有、其他也有：卡片 + 窄条尾部「另有 1 个待处理」。

**提示文案**：`Hub.Notice` 改为带会话名（`「会话 B」的 pwsh 需要审批`）；若 B 不是当前会话，
notice 与窄条合并，不重复刷两条。

### 7.2 会话列表页（SessionsView）

在 Row=1 的 StackPanel（`SessionsView.axaml:67`）里、会话列表之上新增可折叠「待处理」区：

```
┌ 待处理 2 ─────────────────────────────────────┐
│ ● 会话 B · 待审批 pwsh · 12s 后失效            │
│   Agent 想执行一条会修改工作区外文件的命令      │
│   [允许一次] [拒绝] [打开]                      │
│ ● 会话 C · 待回答 · 2 个问题           [去回答] │
└───────────────────────────────────────────────┘
```

- 审批行可就地允许/拒绝（标题+工具+理由+可展开参数）；「打开」跳会话；
- 提问行只给「去回答」（多问题/自由文本需要完整卡片）；
- 跨工作区也显示，行内带工作区名，不依赖当前筛选；
- 从收件箱/通知打开别的会话时，顺手把 `SelectedWorkspaceGroup` 切到该会话所属工作区，
  否则返回列表时当前工作区里看不到它；
- 默认展开；无待处理时不占空间。

**会话行徽标**：`待审批` / `待回答`（`SessionsView.axaml:134-139` 的运行中徽标旁）。
数据源与 `docs/session-states.md` 的 `NeedsInput` 相同；若该设计先落地，直接复用
`SessionAttentionState.NeedsInput`，不要另起一套判断。

**列表头汇总**：`SessionsSummary` 扩展为 `12 个会话 · 3 个运行中 · 2 个待处理`；
`PendingInteractionText`（`MainViewModel.cs:545`）正好接上。

### 7.3 通知

- 审批：标题 `需要审批 · pwsh`，正文首行 `「会话 B」{reason}`；
- 提问：标题 `需要你的回答`，正文首行 `「会话 B」{first question}`；
- 点按 → `OpenSessionByIdAsync(DisplaySessionId)`；子代理 → 父会话；
- 前台且正在看该会话 → 不发（保留 `PlatformIntegration.cs:164-182` 的 `sessionVisible` 判断）；
- 顺手修 `NotifyTurnFinished` 丢 `sessionId`（`docs/session-states.md` §7.1）——不属于本设计，
  但同一片代码，避免两个通知问题各修一次。

### 7.4 无障碍 / 可辨认

- 徽标永远带文字，不只靠颜色；
- TalkBack：`"来自会话 B 的审批请求，工具 pwsh"`；
- 会话标题过长：`TextTrimming=CharacterEllipsis`，桌面 `ToolTip`，手机长按复制（复用现有会话复制）。

---

## 8. 关键规则

### 8.1 归属匹配

- 只按 `DisplaySessionId` 精确匹配；不做「最近会话」「第一个」兜底。
- `ActiveSessionId == null`（列表/设置/桌面页）→ 聊天页不渲染卡片；收件箱照常。
- 会话切换/关闭时卡片随 DataContext 消失；**不**把请求迁移到新会话。

### 8.2 子代理

- `agentId` 是子代理时，归属到最近的可见祖先；卡片带「子代理会话」徽标。
- 理由：子代理会话在手机上不可打开（`SessionFilter` + relay 紧凑列表都过滤），若坚持「只在子代理
  会话显示」，用户永远看不到也答不了；归到父会话是唯一可操作的位置。
- 父链解析失败 → 「未知会话」，仍可就地允许/拒绝（审批）或进收件箱回答（提问）。

### 8.3 多请求优先级

- 同会话：approval 先于 question；同类 FIFO。
- 跨会话：收件箱按 `FirstReceivedAt` 升序；聊天页窄条只显示最早的一个 + 总数。
- 不合并同类请求（每个 `requestId` 独立结算）。

### 8.4 失效、取消、重连

- `cancel` 帧（`DshClient.Interactions.cs:342-352`）：经新增的 `InteractionCancelled` 事件通知 Hub，
  从所有界面移除；收件箱短暂显示「已在桌面处理」（复用 `ResolvedLinger` 8s）。
- `turn/end`（当前会话）：`DismissForSession` 保留（`SessionViewModel.cs:4193`），但只清该会话；
  后台会话没有 `turn/end`，靠 cancel + 超时。
- 超时：优先用 `request.ExpiresAt`（Core 已解析，`Contracts.cs:651-658,679-683`）；缺失时
  approval 10 min / question 30 min 标记「可能已失效」，**不静默删除**；真正移除只靠
  cancel / 断连 / 应答。现状硬编码 2 min / 5 min（`InteractionViewModels.cs:124-125,378`），
  会把仍在等待的请求提前判死，应一并修。
- 重连：host 会向新的 `$events` 流重放仍 pending 的 waterfall（`DshClient.Interactions.cs:11-14`），
  Hub 按 `requestId` 去重，重新解析标题后 `PendingChanged`。**不落盘**。

### 8.5 自动审批

- 桌面 relay 命中规则时请求根本不会到达手机；若手机先收到又收到 cancel，按 §8.4 处理。
- 手机端不再有「自动允许审批」开关（已删除），本设计不引入新的自动应答路径。

---

## 9. 备选方案与取舍

| 方案 | 结论 |
|---|---|
| A. 保留兜底，只给卡片加会话标题/徽标 | 改动最小，但卡片仍画在错误 transcript 里，用户仍可能误答；**否** |
| B. 请求到达时自动跳转到所属会话 | 上下文正确，但抢焦点（正在输入/看历史），多请求时来回跳；只用于**通知点按** |
| C. 所有交互都移到全局弹窗/队列 | 脱离工具调用上下文，与桌面 GUI 不一致；**否** |
| D. relay 推「全局待处理列表」 | `$events` 已全局且完整，无需新协议；**否** |
| **E. 会话归属 + 列表页收件箱（本文）** | 纯客户端、零协议变更、可渐进落地；**选** |

---

## 10. 实现改动点

| 文件 | 改动 | 量级 |
|---|---|---|
| `app/src/DshRemote.App/ViewModels/InteractionHub.cs` | 删兜底；按 `DisplaySessionId` 建索引；`ApprovalFor/QuestionFor/PendingElsewhereCount`；`PendingGroups`；`UpdateSessionCatalog`；`PendingChanged`（UI 线程 marshal）；notice 带会话名 | ~150 行 |
| `app/src/DshRemote.App/ViewModels/InteractionSessionInfo.cs`（新增） | 上下文 record + 解析器（父链上溯、未知回退） | ~90 行 |
| `app/src/DshRemote.App/ViewModels/InteractionViewModels.cs` | `Session`/`SessionTitle`/`SessionSourceText`/`OpenSessionCommand`；`ExpiresAt` 改用宿主值 | ~60 行 |
| `app/src/DshRemote.App/ViewModels/MainViewModel.cs` | `_allSessionsById`（含 subagent）、灌 catalog（缓存+网络）、`PendingGroups` 透出、`OpenSessionByIdAsync` 父会话回退、通知文案 | ~120 行 |
| `app/src/DshRemote.App/ViewModels/SessionViewModel.cs` | `PendingApproval/PendingQuestion/HasOtherPending/OtherPendingText`；订阅/退订 `PendingChanged` | ~40 行 |
| `app/src/DshRemote.App/Views/ChatView.axaml` | 卡片改绑本会话；卡片头标题/徽标；跨会话窄条 | ~40 行 |
| `app/src/DshRemote.App/Views/SessionsView.axaml`(+`.cs`) | 顶部收件箱；行内 `待审批/待回答` 徽标；汇总文案 | ~80 行 |
| `app/src/DshRemote.App/Theme/AppStyles.axaml` | `pending-inbox` / `pending-row` / `cross-session-bar` 样式 | ~30 行 |
| `app/src/DshRemote.Core/Contracts.cs` + `DshClient.Interactions.cs` | 新增 `InteractionCancelled` 事件（`cancel` → `requestId`），供 Hub 立即撤卡 | ~20 行 |
| `app/src/DshRemote.Core/Contracts.cs` + `DshClient.Sessions.cs` | （P2）`GetSessionSummaryAsync(sessionId)`，解析 detail 原始 item | ~60 行 |
| `app/src/DshRemote.App/Services/PlatformIntegration.cs` + `AndroidNotificationBridge.cs` | 通知标题/正文带会话名；可选 `NotifyTurnFinished` 补 `sessionId` | ~15 行 |
| `app/tests/DshRemote.App.Tests/InteractionScopeTests.cs`（新增） | 归属/兜底移除/子代理/未知/cancel/重连去重/收件箱排序 | ~200 行 |
| `app/tests/DshRemote.App.Tests/InteractionInboxProjectionTests.cs`（新增） | Demo 整链：聊天页窄条 vs 卡片、列表收件箱计数、跳转 | ~150 行 |
| `app/tests/DshRemote.Core.Tests/InteractionTests.cs` | 补 detail 解析与 requestId 去重回归 | ~40 行 |

**最小改动集（若只想先止血）**：删掉 `InteractionHub.ActiveApproval/ActiveQuestion` 的
`?? matches.FirstOrDefault()`（2 处），聊天页改绑本会话，卡片头加 `SessionTitle`，
`Hub.Notice` 带会话名——约 50 行，就能消除「在任意会话弹出」；收件箱与子代理解析随后补。

---

## 11. 测试与验收

### 11.1 单测（纯逻辑，fake `IInteractionClient`）

| 用例 | 期望 |
|---|---|
| 当前 A，收到 B 的审批 | `ApprovalFor("A") == null`；`PendingElsewhereCount("A") == 1`；`PendingGroups` 含 B |
| 当前 A，收到 A 的审批 | `ApprovalFor("A")` 返回该请求；不出现跨会话窄条 |
| A、B 各一个审批 | A 的卡片是 A 的；其他会话计数 1；无交叉 |
| 子代理审批（父会话可见） | `DisplaySessionId == 父`；徽标「子代理会话」；`OpenSessionCommand` 开父 |
| 未知会话 | 标题回退短 id；`IsOpenable=false`；仍可应答 |
| `cancel` 到达 | 所有界面移除；收件箱短暂「已在桌面处理」 |
| 桌面先应答（`cancel`） | 卡片立即消失，不等本地 2/5 min 超时 |
| 重连重放同一 `requestId` | 不重复；标题刷新 |
| 从收件箱允许 | `RespondApprovalAsync` 以正确 `requestId` 调用一次；双击 no-op |
| `DismissForSession("A")` | 只清 A，B 保留 |
| 通知文案 | 含 `SessionTitle`，不含其它会话标题 |

### 11.2 手工（模拟器 / 真机）

| 步骤 | 期望 |
|---|---|
| A 触发审批，停在 B | B 无审批卡；有「其他会话有 1 个待处理」窄条；列表页收件箱 1 行；通知带「会话 A」 |
| 点窄条「查看」 | 打开 A；卡在 A；回答后 B 无残留 |
| 列表页收件箱直接「允许一次」 | A 的 Agent 继续；卡片/收件箱消失 |
| 桌面先点允许 | 手机收到 cancel，卡片与收件箱消失并提示「已在桌面处理」 |
| A、B 各一个提问 | 两张卡各归其会话；收件箱 2 行 |
| 子代理审批 | 父会话卡 + 「子代理会话」徽标；「打开」到父会话 |
| 断线重连 | 待处理仍在、无重复、标题正确 |
| 自动审批命中 | 手机无卡、无通知 |
| 切后台/回前台/旋转 | 收件箱与卡片状态不丢 |

### 11.3 回归

```powershell
pwsh -File scripts/run-tests.ps1
pwsh -File scripts/e2e.ps1 -SkipAndroid
pwsh -File scripts/build-apk.ps1 -Install
```

重点：现有审批/提问全链路（`docs/protocol-v1.md` §M2 验收）、自动审批、队列/steer、长会话折叠、
Demo `approval`/`question` 提示词（`Services/DemoDshClient.cs:589-625`）。

---

## 12. 里程碑

| 阶段 | 内容 | 出口 |
|---|---|---|
| **P0（止血，~0.5d）** | 删兜底；聊天页按会话渲染；卡片头标题/徽标；notice 带会话名；跨会话窄条 | §11.1 前 3 条 + §11.2 前 2 行 |
| **P1（收件箱，~1d）** | 列表页收件箱；行内徽标；汇总文案；通知标题/正文；跳转 | §11.1 全绿 + §11.2 前 5 行 |
| **P2（子代理/超时，~1d）** | Core detail 解析；父链归属；未知会话 UX；`expiresAt` 修正；无障碍 | §11.2 全绿 |
| **P3（可选）** | 收件箱内联回答提问、按会话筛选、全局悬浮角标 | 产品确认后再做 |

---

## 13. 兼容与回滚

- **纯 App 改动**；relay / DSH / 网关不需要升级。P2 的 detail 路由 relay ≥0.6 已有，旧 relay 自动降级为
  「未知会话」。
- 回滚：加一个 `InteractionScope` 开关（默认开）可临时退回旧兜底用于对比，不长期保留。
- 版本：App 1.9.0；README 增加一条 changelog，并把本文加入「文档」索引。

---

## 14. 待确认

1. **聊天页跨会话窄条是否允许直接允许/拒绝？** 本设计选择「不允许」（避免脱离上下文误答），
   需要产品确认；若要求快，可只对 `allowed-once` 开放，拒绝仍进会话。
2. **子代理审批归到父会话**是否符合桌面心智？需在真机上与桌面 GUI 对照一次。
3. **超时窗口** 10 / 30 min 是否合适；宿主 `approval/request` 是否稳定下发 `expiresAt`（需实测，
   Core 已解析但当前数据未必带）。
4. **收件箱位置**：当前只在会话列表页；是否需要在设置/桌面页也放一个全局角标（P3）。

---

## 15. 实施记录（2026-12-01）

### 15.1 落地内容

| 层 | 文件 | 内容 |
|---|---|---|
| Core | `Contracts.cs` | 新增 `IInteractionCancellationClient`（`InteractionCancelled`）与 `ISessionDetailClient`（单会话 detail）；`DshClient` 实现两者 |
| Core | `DshClient.Interactions.cs` | `cancel` 帧触发 `InteractionCancelled`（handler 异常只记日志，不破坏 pump） |
| Core | `DshClient.Sessions.cs` | `GetSessionSummaryAsync`：`GET /__relay/sessions/summary?sessionId=`，解析 `{ok,item}`；旧 relay/404 返回 null |
| Core | `Protocol/DshParsing.cs` | 抽出 `ParseSessionSummary`，列表/紧凑列表/detail 共用一套行解析（兼容官方 projection 与 relay 扁平行） |
| Core | `DshClient.cs` | 修复 `CallAsync` 传输重试的**同代等待死锁**（重试不得再 `WaitForConnectionAsync(同 generation)`；401 重试仍换新代） |
| App | `ViewModels/InteractionSessionInfo.cs`（新增） | `InteractionSessionInfo` + `InteractionSessionResolver`（父链上溯 ≤8 层、未知会话回退短 id） |
| App | `ViewModels/InteractionHub.cs` | 删除 `ActiveApproval/ActiveQuestion` 兜底；按 `DisplaySessionId` 的 `ApprovalFor/QuestionFor/PendingElsewhereCount/PendingSummaryFor`；`PendingGroups` 收件箱；`UpdateSessionCatalog`；`InteractionCancelled` → 立即撤卡；`expiresAt` 优先 |
| App | `ViewModels/InteractionViewModels.cs` | 卡片/收件箱的会话标题、来源徽标、`OpenSessionCommand`、TalkBack `AccessibilityLabel`；审批 10 min / 提问 30 min 本地兜底；`MarkCancelled` |
| App | `ViewModels/MainViewModel.cs` | 全量会话表（含 subagent）与工作区标题；`UpdateSessionCatalog`；收件箱展开/计数/汇总；行内待处理徽标；`OpenSessionByIdAsync` 子代理→父会话、切换工作区；通知带会话名 |
| App | `ViewModels/SessionViewModel.cs` | `PendingApproval/PendingQuestion/OtherPending*` + `OpenOtherPendingCommand`；订阅/退订 `PendingChanged` |
| App | `Views/ChatView.axaml` | 卡片改绑本会话；卡片头会话标题/徽标；跨会话窄条；卡片/窄条 `AutomationProperties.Name`；不再出现 `Hub.ActiveApproval` |
| App | `Views/SessionsView.axaml` + `SessionListViewModel` | 顶部「待处理」收件箱（可折叠、限高滚动）；会话行 `待审批/待回答` 徽标 |
| App | `Theme/AppStyles.axaml` | `cross-session-bar` / `pending-inbox` / `pending-group` / `pending-row` |
| App | `Platform/NotificationBridge.cs` + Android 实现 + `PlatformIntegration.cs` | 通知正文带会话名；`NotifyTurnFinished` 补 `sessionId`（点按直达） |
| Tests | `InteractionScopeTests.cs`（新增 11 条） | 归属/无兜底/双会话/子代理/未知/cancel/仅清本会话/宿主过期/目录刷新/通知文案 |
| Tests | `InteractionTests.cs` / `SessionSummaryClientTests.cs` | `cancel` 事件；detail 解析与 404 降级 |
| Tests | `FollowClientTests.cs` | 修正 `assistantStream` 默认值断言（P0-2 起默认不请求） |

### 15.2 与设计的差异

- 卡片头默认只显示**会话标题**；来源徽标只在「子代理会话 / 未知会话」时出现。卡片已经按会话渲染，再标「其他会话/当前会话」反而增加噪音。
- `cancel` 到达时立即从卡片/收件箱移除并弹 notice，不再做「已处理」行 linger（收件箱行会消失，用户看到的是顶部提示）。
- 收件箱按「会话」分组（`PendingSessionGroup`），审批可直接允许/拒绝，提问只提供「去回答」；与 §4.3 一致。
- 子代理 attribution 不依赖 relay 变更：`InteractionHub` 用 `ISessionDetailClient` 按需取 `parentSessionId`（relay ≥0.6 已有 detail 路由；旧 relay 降级为短 id）。

### 15.3 验证

| 项 | 结果 |
|---|---|
| Core 单测（fallback runner） | **191/191** |
| App 单测（fallback runner） | **117/117**（新增 `InteractionScopeTests` 11 条 + 原有回归） |
| Desktop 构建 | 0 warning / 0 error |
| Android 构建（含 XAML 编译） | 0 warning / 0 error |
| 桌面 demo `--demo-chat-approval` | 启动 12 s 无 Avalonia binding 错误；审批卡带会话标题 |
| 说明 | 本机 `dotnet test` 仍受 Win32Exception 5 限制（仓库已知），统一用 `scripts/test-fallback`；未做真机截图/双会话 UI 自动化，留待发布前手测 |

验证过程中发现并修复了一个**既有**死锁：`CallAsync` 在传输错误重试时再次等待同一 `generation`，导致 `HttpTransportFailure_DoesNotAbortTheMuxSocket` 永久挂起（该测试在 HEAD 上同样挂起）。修复后该用例通过，全套 Core 测试可跑完。

### 15.4 已知限制

- 提问必须进入所属会话回答（收件箱只跳转）；审批可在收件箱就地处理。
- 收件箱目前只在会话列表页；设置/桌面页仍是通知兜底。
- 子代理的父链在「relay 紧凑列表隐藏 subagent 且 detail 路由不可用」时只能显示为未知会话；请求仍可应答。
- 未做真机双会话视觉验收；发布前建议按 §11.2 手测一遍。
