# 会话落点（进入会话时看一眼就知道看到哪）

> 目标读者：改聊天页滚动 / 会话已读逻辑的人。本文记录**已实现**的行为与取舍，配合
> [session-states.md](session-states.md)（未读水位语义）与 [session-states-ui.md](session-states-ui.md)（列表行视觉）阅读。
> 现状基线：App 1.9.x、Avalonia 12.1.5。

## 1. 问题

打开一个会话时，`ChatView` 的行为是"永远到底"：

```csharp
// 改动前：ChatView.Attach()
ScrollToEndSoon();
```

再加上首窗历史是分批 `Messages.Add` 的，`OnTranscriptChanged` 每批都再滚一次。于是：

| 场景 | 改动前 | 用户真正想要的 |
|---|---|---|
| 会话跑完，手机没看 | 打开 → 底部：只看到答案结尾，答案开头要往上划 | 从**最后一轮问答的输出开头**读起 |
| 上次看到一半就退出 | 打开 → 底部：位置丢了，要重新往上划几百行去找 | 回到**上次看到的位置**继续往下读 |
| 正在跑 | 打开 → 底部，跟随实时输出 | 不变（底部就是最新输出） |

两个诉求共用一个机制：**进入会话时不是"滚到底"，而是"定位到一个块"**。

## 2. 目标与非目标

**目标**

1. 未读会话落在最后一轮 fold 的顶部（折叠标题 + 最终答案），不再落在底部。
2. 读到一半的会话按会话恢复上一次的阅读位置（跨页面切换、跨 App 重启）。
3. 首帧就是正确位置：不允许"先到底、再跳上去"的闪动。
4. 落点是**粘住**的：Markdown 分帧渲染把上方内容撑高时，锚点不漂。
5. 半读位置不在已加载窗口里时，有界地补一页历史；补不到就落窗口顶部，绝不悄悄退回底部。
6. **不放**"回到最新"浮标（2026-12-02 移除）：锚定模式下回到最新靠手动下滑，滚到距底 96dp 内自动恢复跟随。

**非目标**

- 不改 DSH 宿主/relay 协议（纯手机端）。
- 不做"新内容"分隔条（见 §11）。
- 不改"打开即已读"的水位语义（见 §8.2）。
- 不改 transcript 的虚拟化/渲染策略（仍是全量实例化 + Markdown 排队分帧）。

## 3. 落点规则（产品已拍板，2026-12-01）

```csharp
// Services/ReadingLanding.cs
public static LandingPlan Decide(SessionAttentionState state, bool running, ReadingAnchor saved)
{
    if (running || state == SessionAttentionState.Running) return LandingPlan.Tail;
    if (state is Finished or Failed or NeedsInput) return LandingPlan.NewestTurn;
    return saved.IsUsable ? LandingPlan.Resume(saved) : LandingPlan.Tail;
}
```

| 会话状态 | 落点 | 尾随实时输出 |
|---|---|---|
| 正在跑（`running`） | 底部 | 是 |
| 未读（完成/失败/待应答） | 最后一轮 fold 顶部（-8dp 引导位） | **否** |
| 已读 + 有保存位置 | 保存的块 + 块内偏移 | 否（除非落点就在底部 96dp 内） |
| 已读 + 无位置 / 首次见 | 底部 | 是 |

三条拍板结论（原方案讨论中的三个岔路）：

1. **未读多轮 → 落最后一轮**，不是"第一个未读轮"。一次离开通常只有一轮跑完；连续多轮时用户要的是最新结果。
2. **正在跑的会话仍然落底部**：没有"已完成的输出"可读，且用户打开它就是为了看实时输出。
3. **接受首帧不滚底**：改为直接渲染在答案处（配合 §5.1 的全量抑制），不和 `ScrollToEndSoon` 抢节奏。

"最后一轮"在数据上是 `Timeline` 里**最新一个可识别的块**：

- 通常是那一轮的 `ChatTurnViewModel` fold（已结束的轮次折叠后只有一行标题，紧跟最终答案）；
- 若该轮刚起、还没有 fold（只有 prompt），就落在那个 prompt 上。

## 4. 锚点模型

```csharp
public readonly record struct ReadingAnchor(ReadingAnchorKind Kind, long Value, double Offset);
// Kind = Turn（ChatTurnViewModel.Turn）| Seq（ChatMessageViewModel.Seq）
// Offset = viewportTop - blockTop（内容坐标，有符号）
```

三条"不要用"：

| 不用 | 原因 |
|---|---|
| `Timeline` 索引 | `LoadOlder` 前插会整体平移（`Messages.Insert(0,…)`），压缩重建也会挪位 |
| 距底部距离 | 新轮次一追加立刻错位，而"未读"恰恰意味着底部在变 |
| 消息文本/时间 | 不是身份；同一毫秒内可以有多条 |

`Offset` 有符号的用处：当视口顶部那一块没有持久身份（用户刚发出的乐观气泡，`Seq == null`）时，
锚到**下一个**可识别块，偏移自然为负，恢复出来的像素位置一样。

锚点解析（`ReadingLanding.IndexOf`）按"精确命中 → 最近的更早一块 → -1"退化：压缩重写 surface、
窗口被裁剪都会让原块消失，此时退回上一块而不是最新的内容。

## 5. 视图层：一个定位状态机

实现在 `Views/ChatView.axaml.cs`（`StartLanding` / `BeginLanding` / `PumpLanding` / `FinishLanding`）。

### 5.1 首帧不滚底

`StartLanding()` 在 `DataContext` 绑定时就跑：

- tail 落点：行为与改动前一致（`ScrollToEndSoon()`）；
- 其他落点：**立刻** `_suppressAutoScroll = true` 且 `_followTail = false`。

这样首窗分批加入、`TranscriptUpdated` 连发时都不会把视图拉到最底——不会出现"先闪到底再跳上去"。
定位本身等到 `SessionViewModel.FirstWindowLoaded`（首窗进 `Timeline` 之后）。

### 5.2 定位 + 粘住

`BeginLanding()` 解析 anchor → 找到块容器 → `Offset = blockContentY + anchor.Offset`。
容器通过 `DataContext` 引用相等在可视树里找（transcript 是非虚拟化 `ItemsControl`，所有行都已实例化）。

一次 `Offset` 写入不够：Markdown 是**排队 + 分帧**渲染的（`MarkdownRenderQueue`，
`MarkdownBodyView`），锚点**上方**的块会在 1–2 秒内继续变高，锚点 y 因此持续上移。
所以 50ms 的 `_landingTimer` 每次重新测量并补偿：

```
wanted = ContentY(container) + anchorOffset
if |wanted - Offset.Y| > 0.5 → Offset.Y = wanted
```

收尾条件：`MarkdownRenderQueue.IsIdle` 且连续 2 次测量无位移 → `settled`；兜底 2.5s → `deadline`。
用户一碰 transcript（`PointerPressed` / 滚轮，tunnel 阶段）→ 立刻 `FinishLanding("user scroll")`，不与用户抢。

坐标系注意：`ContentY` 用的是"块在 `ScrollViewer.Content` 里的局部 y"，也就是 `Offset` 自己的坐标系，
不依赖 `ScrollViewer.Padding` 是否计入视口——闭着环测量，padding 不参与换算。

### 5.3 锚点不在窗口里

首窗只有最新 30 条消息（裁到 90 个事件行），半读位置可能在更早处。`TryLandingReadAhead()`：

- 最多补一页 `LoadOlderCommand`（4s 看门狗兜底），`OlderPageInserted` 回来后重新解析；
- 仍找不到 → **落当前窗口顶部**并在 trace 里写明，绝不退回底部；
- 补页期间 `_landingReadAhead` 会让 `OnOlderPageInserted` 跳过"按 extent 差补偿旧位置"的分支
  （那次补偿是给真人往上翻用的，这里马上要重新定位）。

### 5.4 释放后的尾随

`FinishLanding` 里 `_followTail = DistanceFromEnd() <= 96`：落点本来就在底部（短会话被 `maxOffset` 钳住）时
自动恢复跟随；落在历史里则**不**跟随——实时输出不能把正在读答案的人拽走。

回到最新不再有浮动按钮：手动下滑即可，`OnMessagesScrollChanged` 在距底 96dp 内把 `_followTail` 置回 `true`，
之后新输出继续自动跟随。浮标曾作为"锚定模式的唯一出口"存在，但在手机上它悬在正文右下角、压住答案最后几行
（见 2026-12-02 反馈），而"继续往下划"本身就是最自然的出口，故整个控件与它的显示判定一起删除。

## 6. 持久化

复用 attention 文档（`cache/attention.<desktopKey>.json.gz`，schema 1），
`SessionAttentionRecord` 增加三个字段：

```jsonc
{"anchorKind":1,        // 0=None 1=Turn 2=Seq
 "anchorValue":17,      // turn 号或 seq
 "anchorOffset":-8.0}   // 有符号像素
```

旧文档缺字段时默认 `None`，不需要升 schema、不需要迁移。`Clone()` 带上这三个字段（`Save()` 写的是克隆）。

报告时机（`ChatView.SaveReadingAnchor`）：

- 滚动停止 600ms 后（`ScheduleAnchorCapture`，长距离拖动只记一次）；
- 视图 detach / 切换会话 / App 退到后台（`PlatformServices.AppForegroundChanged(false)`）。

写盘时机（`MainViewModel.OnSessionReadingAnchorObserved`）：收到报告后 2s 防抖写一次；
退后台时在 `DispatcherPriority.Background` 上补一次 flush（聊天页的同一事件报告先跑完）。

为什么用"报告 + 防抖"而不是"退出时算一次"：退出顺序不可靠——`BackToListAsync` 里
`CurrentSession = null` 触发的 detach 与 `CloseSessionInBackgroundAsync` 的取消订阅谁先谁后不确定。
持续报告让 VM 里始终有最新值，退出只是"最后一次报告已经落盘"。

## 7. 改动清单

| 文件 | 内容 |
|---|---|
| `app/src/DshRemote.App/Services/ReadingLanding.cs`（新增） | `ReadingLandingMode` / `ReadingAnchorKind` / `ReadingAnchor` / `LandingPlan` / `Decide` / `NewestTurnAnchor` / `IndexOf` / `IdentityOf` |
| `app/src/DshRemote.App/Services/SessionAttention.cs` | 记录加 `AnchorKind` / `AnchorValue` / `AnchorOffset` + `GetAnchor` / `SetAnchor` + `Clone` |
| `app/src/DshRemote.App/ViewModels/SessionViewModel.cs` | ctor 接 `LandingPlan`、`Landing` / `IsHistoryLoaded` / `ReadingAnchor`、`FirstWindowLoaded`、`ReadingAnchorObserved`、`SetReadingAnchor` |
| `app/src/DshRemote.App/ViewModels/MainViewModel.cs` | 打开前 `ReadingLanding.Decide`（在 `MarkSessionRead` 之前）、订阅并防抖落盘、退后台 flush、dispose 停表 |
| `app/src/DshRemote.App/Views/ChatView.axaml.cs` | 落点状态机（首帧抑制 / 计时器补偿 / 有界回补 / 用户接管 / 释放）、锚点上报与防抖、`DSHREMOTE_SCROLL_TRACE` |
| `app/src/DshRemote.App/Views/ChatView.axaml` | `TimelineList` 命名（`↓ 最新` 浮标已于 2026-12-02 删除） |
| `app/tests/DshRemote.App.Tests/ReadingLandingTests.cs`（新增） | 落点规则 + 锚点解析（纯逻辑，含"块消失 → 退到上一块"） |
| `app/tests/DshRemote.App.Tests/SessionStateProjectionTests.cs` | 未读打开 → `NewestTurn`；已读 + 有位置 → `Resume`；上报后跨重启仍在 |

## 8. 边界与已知行为

### 8.1 行为表

| 场景 | 行为 | 说明 |
|---|---|---|
| 短会话（不足一屏） | 落点被 `maxOffset` 钳到底部 | 与"到底"等价，无需特判 |
| 会话被压缩（surface 重写） | 锚点块的 seq 消失 → 落到最近的更早一块 | 压缩卡本身也有 seq 锚点 |
| 缓存首屏命中、窗口更短 | 允许首次解析失败，读补页/follow 增量后再解析一次 | 定位失败时才落窗口顶部 |
| 离线 / `LoadOlder` 失败 | 4s 看门狗后落窗口顶部 | 不阻塞、不重试成环 |
| 正在跑 + 上一轮未读 | 落底部 | §3 拍板 2 |
| 通知点开 / 未读筛选点开 | 与列表打开同一条路径 | 都走 `OpenSessionAsync` |
| 键盘弹出改变视口高度 | 落点收尾后不再补偿 | 用户此刻在输入，位置稳定优先 |
| 长截图 | 落点期间仍会先收尾再开始截图 | — |
| 桌面头（鼠标） | 滚轮同样会打断落点补偿 | `PointerWheelChanged` tunnel |

### 8.2 已读语义（未改）

"打开即已读"保持不变：`OpenSessionAsync` 在首窗落地前就 `MarkSessionRead`。
代价是"落点在答案开头、只看了第一屏就退出"也被记为已读。

改成"滚过未读块才已读"需要引入待确认水位 + 延迟 `MarkRead` + 处理"进了页面一直没滚"，
复杂度不成比例；暂不做（§11）。

### 8.3 与"未读"多轮的关系

连续多轮未读时只落最后一轮：用户会跳过中间轮次的答案（但列表的未读标记在打开时就清了）。
如果以后要"从第一个未读轮读起"，只需改 `Decide` 的返回（`NewestTurn` → `FirstUnreadTurn`），
锚点模型和视图状态机都不用动。

## 9. 验收

### 9.1 单测

```powershell
pwsh -File scripts/run-tests.ps1                      # Core + App（含新增 13 条 ReadingLanding 用例）
pwsh -File scripts/run-tests.ps1 -Filter ReadingLanding
```

新增断言点：

| 用例 | 期望 |
|---|---|
| running + 未读 | `Tail` |
| 完成未读 / 失败未读 / 待应答 | `NewestTurn` |
| 已读 + 有位置 | `Resume` 且 anchor 原样带回 |
| 已读 + 无位置、首见 | `Tail` |
| 最新块是 fold / 是 prompt / 无可识别块 | Turn 锚 / Seq 锚 / `None` |
| 索引解析：精确、块消失、没有更早的块、空 transcript | `i` / 更早的 `i` / `-1` / `-1` |
| 落点决策：未读会话打开 | `CurrentSession.Landing.Mode == NewestTurn` |
| 上报锚点 → 重建 store | anchor 三字段一致 |

### 9.2 手工验收（模拟器 / 真机）

| 步骤 | 期望 |
|---|---|
| 桌面跑完一轮 → 手机点该会话 | 首屏就是折叠标题 + 答案开头，**不闪底部**；顶部有 8dp 留白 |
| 往上划到历史中段 → 返回列表 → 再进 | 回到刚才的位置（不是底部） |
| 同上，然后杀掉 App 重进 | 位置仍在（attention 文档已落盘） |
| 打开未读会话后不滚动，等 3s 再返回 | 再进仍是答案开头（落点收尾时已上报） |
| 在锚定位置时该会话继续输出 | 视图**不动**；手动下滑到底部后恢复跟随（没有浮标） |
| 长答案（Markdown 分帧）会话 | 落点后 1–2s 内答案开头不被推走（`settled` 收尾） |
| 半读位置在更早的历史（> 首窗） | 自动补一页后落到位；日志有 `one older page` |
| 离线打开有半读位置的会话 | 落窗口顶部，不卡死、不退到底 |
| 正在跑的会话 | 与改动前一致：底部 + 跟随 |

### 9.3 诊断

`DSHREMOTE_SCROLL_TRACE=1`（Debug 构建）打印 `[Landing]` 行：

```
[Landing] land mode=NewestTurn anchor=Turn:7 index=9 offset=2140.0 extent=3891.0
[Landing] save anchor=Turn:7 offset=-8.0
[Landing] done: settled offset=2140.0
```

真机上定位问题基本靠这三行：`anchor` 说明判定、`index` 说明窗口里有没有、`done:` 说明是
`settled` 还是 `deadline`/`user scroll`。

## 10. 被否掉的备选

| 方案 | 为什么不用 |
|---|---|
| 从底部距离恢复 | 新内容追加即错位，而未读恰恰意味着底部在动 |
| 只恢复 `Offset` 绝对值 | 窗口长度、缓存命中、`LoadOlder` 都会变 |
| 先到底再往上跳 | 可见闪动；长会话要等滚完才能跳 |
| 强制同步渲染整段 Markdown | 首屏卡死（`MarkdownRenderQueue` 就是为此存在） |
| 用 follow 的 cursor 当锚点 | cursor 是流位置不是内容身份，压缩/裁剪后不可逆 |
| 靠虚拟化 + `ScrollIntoView` | transcript 没虚拟化；`BringIntoView` 是"最小可见"，不是顶端对齐 |
| 退出时才算一次位置 | 依赖 teardown 顺序，不可靠（见 §6） |

## 11. 未做（刻意留的下一步）

1. **「以下为新内容」分隔条**：在未读起点上方插一条只读 marker 行。视觉收益明显，但要改
   `RebuildTimeline` 的 desired 列表并处理它的生命周期，独立于落点做更稳。
2. **滚过才算已读**：见 §8.2。
3. **"第一个未读轮"落点**：见 §8.3，规则层一行可换，但需要产品判断。
4. **跨端已读同步**：与 [session-states.md](session-states.md) 的 P3 同一件事。
