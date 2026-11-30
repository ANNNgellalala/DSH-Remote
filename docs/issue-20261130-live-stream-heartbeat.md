# 长会话后台期间 WebSocket 被内容挤占 → 假性断开（2026-11-30）

> **状态：已实施并上线（2026-11-30）**。网关 0.5.0、relay 0.7.2、App 1.8.6(46)。
> 真实链路实测：会话内容隧道字节 **2.05× 缩减**（`gzFrames=2 / gzSavedBytes=233,200`，原 ~456 KB → 223 KB）。
> 见文末「§8 实施与验证」。配对未变：remote token `4f8e…0a15`、网关 SPKI `b6c690f0…21b8`。

**结论：问题真实存在，但根因不是"带宽不够"，而是四件事叠加在一条连接上：**

1. **单连接同时承载"海量会话内容"和"带硬超时的活性信令"**，而整条手机→网关→连接器→DSH 链路**没有任何流控/背压**；
2. **手机端熄屏后停止读取**（无 `WakeLock`），对端要么把积压无界缓冲起来，要么按心跳超时**主动断链**；
3. **手机端对"已连接但静默"完全没有检测手段**（无读超时、无应用级心跳、心跳超时又被默认值关掉）；
4. **一个无关 HTTP RPC 的传输错误会直接 Abort 整条 mux**，把一次小的抖动放大成"一次完整重连"。

外加两处**内容放大**：后台仍以 `assistantStream:true` 请求客户端根本不用的 token 级增量；内层 WS 关掉了 `permessage-deflate`，隧道又 base64 (+33%)。

---

## 1. 现象与两条真实因果链

用户描述："发起会话后不实时查看，等结束后再看，WS 被大量会话内容占用，心跳中断，出现断开假象，必须重连。"

这与代码里能证明的两条链路完全吻合，**取决于连接走哪条拓扑**：

### 链路 A：公网网关模式（`wss://<vps>:9443`，当前 `config/dshremote.settings.json` 的部署）

```
手机 ──WSS──> 网关 vps/gateway.mjs ──隧道(JSON+base64)──> 桌面 relay/src/gateway.mjs
                                                            └──> relay/src/proxy.mjs ──> DSH 127.0.0.1
```

1. 手机熄屏 → Android 挂起 CPU（进程被前台服务保活，但**线程不跑**：接收泵、15 s 保活写、所有 `DispatcherTimer` 全停）——证据：全仓无 `WakeLock`/`WifiLock`，`MainActivity.OnPause` 只翻一个静态标志（`MainActivity.cs:746-751`）。
2. 没人读 → 网关把该手机 socket 的后续帧**无界缓冲在 Node 用户态内存**里（`vps/proto.mjs:496-505` 的 `send()` 忽略 `socket.write()` 返回值，`sendText/sendMessage` 一律 `return true`；连接器 `relay/src/gateway.mjs:260-268` 同样）。
3. 同时 follow 订阅在后台继续推全量事件，桌面连接器也不 `pause()` 内层 socket（`relay/src/gateway.mjs:557-573`），继续 base64 转封装 → **VPS 内存与缓冲队列随会话时长线性增长**。
4. 用户回来 → 一次性倾泻 MB 级 backlog → 事件被逐条 `Dispatcher.UIThread.Post`（`SessionViewModel.cs:2190`）后按 128 条/120 ms 批量应用，**每批一次 `RebuildTimeline()`**（`SessionViewModel.cs:94-97, 3092-3173`）→ 界面长时间"看起来死掉"。
5. 期间只要**任意一个 HTTP 请求**（历史页、`session/state`、列表刷新）出现传输层错误 → `SignalTransportFailure` → `mux.Abort(...)`（`DshClient.cs:576-589, 630-639`）→ supervisor 重新 `/connect` + 新 WS + 重开 `session/follow`（**又一次快照**）→ 用户看到"断开，必须重连"。

> 注意第 5 步：这不是"网络断了"，而是**应用主动扔掉了这条健康的 WS**。这是"假性断开"最直接的制造者。

### 链路 B：LAN/直连模式（`localPairingUri` → `relay` 的 8443）

`relay/src/proxy.mjs:915-916` 对 WS 是**字节级 `pipe`**，所以 **DSH 就是手机的直接对端**：

1. DSH host 每 `websocketHeartbeatIntervalMs`（默认 **2000 ms**）发 Ping，**连续两个周期无活动断链**（≈4 s 判定）——`docs/research/dsh-internals.md:293`（该文档标记为已验证）。
2. 心跳 Ping/Pong、会话内容、以及手机 15 s 一次的保活 PONG **都排在同一条 TCP 连接上**（FIFO，无法插队）。
3. 熄屏 / CPU 挂起 / 或大 backlog 排队 → PONG 迟迟回不去 → **DSH 主动断链** → 手机 `ReceiveAsync` 出错 → `Reconnecting`。
4. 这就是字面意义上的"**心跳被大量内容挤掉**"：内容越多，Ping 越晚，超时越必然。

**因此：现象真实。A 与 B 的差别只在于"谁先动手"——A 是数据在网关侧无界堆积后由应用自己的 Abort 收尾；B 是 DSH 的 4 s 心跳判定直接断链。**

---

## 2. 可复现的实验（仓库自带帧实现，约 3 秒跑完）

调查阶段用一次性脚本（`_scratch/heartbeat-starvation/probe.mjs`）验证过；该脚本已**固化为正式回归测试**
[`vps/test/backpressure.test.mjs`](../vps/test/backpressure.test.mjs)，两者用同一份 **`vps/proto.mjs` 的
`WsConnection`/`WsFrameParser`** 复现两种写路径：约 9 MiB「会话内容」+ 客户端停顿（模拟熄屏）+ 限速下行
（模拟恢复时带宽），中途塞一个心跳 PING 并计时送达。

```powershell
cd vps; node --test --test-isolation=none test/backpressure.test.mjs
```

调查阶段实测（本机 Node v24.14，18.8 MiB 内容 / 停顿 3 s / 12.6 Mbps）：

| 写路径 | 用户态堆积峰值 | 是否感知到 `write()=false` | 心跳延迟 |
|---|---:|---|---:|
| `naive`（= 旧的 `WsConnection.send` / `writeFrame`） | **19,028 KiB** | 否（API 根本不返回信号） | **5.37 s** |
| `fixed`（遵守 `write()` 返回值 + `drain` 续写） | **16 KiB** | 是 | **0.09 s** |

> 对照 DSH 的 ≈4 s 判定：naive 路径**必然**被判定为死亡；`fixed` 路径即使带宽一样、内容一样，心跳也只延迟 0.09 s。
> 说明**问题不在"内容多"，而在"没有流控"**——一旦写端愿意停手，心跳永远排在很短的队列后面。
> 固化后的测试把结论写成断言：不受控 → 积压 >1 MiB 且心跳延迟 >1 s；按水位暂停 → 积压 ≤512 KiB 且 <1 s。

---

## 3. 代码级证据清单

| # | 事实 | 位置 |
|---|---|---|
| 1 | 手机保活不覆盖 CPU：无 `WakeLock`；前台服务只保进程 | `MainActivity.cs:746-751`、`ConnectionForegroundService.cs:9-13`（FGS 不持 socket） |
| 2 | 传输层无读超时；「已连接但静默」永远发现不了 | `MuxConnection.cs:156-199`、`MuxWire.cs:148-184` |
| 3 | 手机 WS 保活永不超时：`KeepAliveInterval=15s` 但 `KeepAliveTimeout` 保持 .NET 默认 `InfiniteTimeSpan` → 只发 unsolicited PONG | `ConnectionLauncher.cs:74`、`dotnet/runtime` `ClientWebSocketOptions.cs` 注释 |
| 4 | 网关 WS 写路径忽略背压 | `vps/proto.mjs:496-505`、`relay/src/gateway.mjs:260-268` |
| 5 | 连接器读内层 socket 不 `pause()` → 桌面侧也无界堆积 | `relay/src/gateway.mjs:557-573` |
| 6 | 手机侧所有队列无界（mux 流 + follow 订阅） | `MuxConnection.cs:46-51`、`DshClient.Follow.cs:32-38` |
| 7 | 无关 RPC 的传输错误 Abort 整条 mux | `DshClient.cs:576-589, 630-639` |
| 8 | 后台仍请求 `assistantStream:true`，而客户端**丢弃**这些帧 | `DshArgs.cs:106,117-120`、`DshClient.Follow.cs:67,236,396` |
| 9 | 内层 WS 被删掉 `sec-websocket-extensions` → 无 `permessage-deflate`；隧道 base64 +33% | `relay/src/gateway.mjs:537`、`docs/traffic.md:104` |
| 10 | 隧道心跳与业务同队列：20 s ping / 60 s pong 超时；网关 60 s 无帧判桌面离线 | `relay/src/gateway.mjs:27-29,342-354`、`vps/gateway.mjs:1082-1099`、`vps/config.mjs:106` |
| 11 | 手机无「活性交叉校验」：`state.Cursor` 与 `_lastSeq` 从不比较 | `SessionViewModel.cs:2578-2603` |
| 12 | 已有缓解但仍会堆积：`_liveQueue` 无界、每事件一次 Post、每批全量重建 | `SessionViewModel.cs:94-97,2190,3092-3173` |
| 13 | 事件在首屏就绪前进入 `_pending` 且**永不 drain**（顺带 bug） | `SessionViewModel.cs:3083-3087`、声明 `:30`、`Clear` `:1654` |

---

## 4. 解决方案

按「代价 / 收益」排序；P0 全部是**不碰协议**的止血，P1 是根治。

### P0-1 不可见即退订（收益最大，成本最低）

- **App**：`OnPause` / 会话视图不可见 / 断前台 超过 N 秒 → `_cts.Cancel()` 掉 `session/follow` 消费者；**保留 `$events`**（审批/提问/完成通知走它，量极小）。
- 恢复时用已有机制续订：`SeedFollowBaseline(lastSeq,cursor)` + `OpenSessionAsync` 或 `session/events` 精确补洞（`DshClient.Follow.cs:234-359`、`SessionViewModel.cs:2205-2249` 已经具备）。
- 效果：**没人看就没人推**。长 30 分钟的会话在后台只剩零星的 `$events`，WS 天然不会积压，两个链路的触发条件同时消失。

### P0-2 关掉客户端不用的增量流

`DshArgs.Follow(..., assistantStream: false)`：`DshArgs.cs:106` 默认改 `false`，`DshClient.Follow.cs:67,236` 显式传 `false`。
客户端本来就只在 `DshClient.Follow.cs:396` 注释里承认它是"不可持久化的进程内增量"且**从不消费**。保守做法：留一个 `DshClientOptions.AssistantStream` 开关，默认 false，实测确需"逐字动画"时再打开（但当前 UI 的逐字效果是本地 reveal 泵做的，不需要它）。

### P0-3 不要因为别人的错砍掉自己的 WS

`SignalTransportFailure` 收窄为：**只有 401/403（cookie/Peer 失效）或 mux 自身报错**才 `Abort`。
HTTP 5xx / 超时 / 单请求 reset 只让该次 RPC 失败（`DshRemoteException(Codes.Transport)`），**不动 WS**。
（现在的行为等于"一次历史页 502 → 整条连接重来 + follow 重新快照"，是"假性断开"最大的放大器。）

### P0-4 手机端补上真正的活性判定

三选一或组合：
- `socket.Options.KeepAliveTimeout = TimeSpan.FromSeconds(45)`（配 `KeepAliveInterval=15s`）→ .NET 会发 PING 并要求 PONG，45 s 内没 PONG 自己 Abort；
- 或读路径加超时（`ReceiveAsync` + 独立 CTS，例如 90 s 无帧判死）；
- 或 App 级心跳：每 20 s 打一次 `GET /__gateway/health`（或 `POST /api/session/list` 轻量 RPC），带外判定，**不受 backlog 影响**。

### P1-1 端到端背压（根治"内容挤占"）

1. `WsConnection.send()` 返回 `socket.write()` 的真实结果；新增 `bufferedAmount`/`writableLength` 暴露。
2. **网关**：某手机 socket 缓冲超过 watermark（如 1–2 MiB）→ `tunnel.pause()`（暂停从连接器读帧）+ 给连接器发 `{"kind":"ws-pause","id"}`；降到低水位再 `resume` + `ws-resume`。
3. **连接器**：收到 `ws-pause` → `entry.socket.pause()`（DSH 端自然背压）；`ws-resume` → `resume()`。
4. 效果：VPS/桌面内存有界；心跳帧不再排在 MB 级数据后面；恢复时是"按水位补"，不是"一次性倾泻"。
（`vps/resources-http.mjs:408` 已经在 HTTP 下载路径处理了 `drain`，说明这是既有范式，补齐 WS 即可。）

### P1-2 压缩 + 合批

- 连接器**不要**删除 `sec-websocket-extensions`（`relay/src/gateway.mjs:537`），让内层 WS 走 `permessage-deflate`；
- 或在隧道对 `ws-msg` 的 `b64` 前加 `gz` 标志（网关侧已具备 `maybeCompressResponse` 的同款依赖）；
- 网关按时间窗（如 20 ms）/体积窗（如 64 KiB）把多条 `ws-msg` 合并成一帧下发，降低帧开销与 JSON 包装比例。

### P1-3 心跳与数据隔离（解决"心跳被挤掉"的语义）

即使有背压，也建议把"活性"从业务通道里拿出来：
- 网关对每条手机 WS 主动 `ping()`，60 s 无 pong 关闭（现在对手机 WS **没有任何超时**，坏连接只能靠 TCP 自己死）；
- DSH 侧把 `websocketHeartbeatIntervalMs` 从 2 s 放宽到 ≥30 s（若可配），避免 4 s 判定把任何抖动都判死；
- LAN 模式下这一条尤其关键：DSH 的 Ping **必须**能被手机在毫秒级回应，否则任何惊群都会误杀。

### P2 体验与正确性

- 复活时**先画最新窗口**（`session/events` 最新一页 + 缓存），backlog 折叠成"N 条新消息"提示，而不是逐条重放；
- `_liveQueue` 改有界 + 每 tick 16 ms 时间预算（现在 128 条/120 ms + 每批全量重建）；
- 修 `_pending` 永不 drain（`SessionViewModel.cs:3083-3087`）；
- `RefreshStateAsync` 比对 `state.Cursor` 与 `_lastSeq`，发现静默缺口主动 resync（现在完全靠 I/O 错误才会发现）；
- `WakeLock`：若坚持"后台常驻接收"，必须持 `PARTIAL_WAKE_LOCK`（并处理 Android 15+ `dataSync` 前台服务 6 h/24 h 上限的 `onTimeout`）；否则应把 P0-1 当作默认策略。
- 观测：`DiagnosticsLog` 记 WS 帧率/字节/backlog 峰值/重连原因；网关注入 `buffered`、`pause` 计数与 `/__gateway/health` 暴露，便于现场判定走的是 A 还是 B。

---

## 5. 最小改动集（若只想改一处）

> **P0-2（`assistantStream:false`）+ P0-1（不可见即退订）+ P0-3（不 Abort 健康 WS）** 三项合计不到 100 行，就能同时消除"内容放大"和"假性断开放大"，其余是纵深防御。

## 6. 验证方式

1. **有界性基线**：`cd vps; node --test --test-isolation=none test/backpressure.test.mjs` —— 断言"不受控写路径会堆积且心跳被饿死"，防止 naive 写路径回流主干。
2. **网关慢消费者单测**：同上文件，断言（a）网关内存/`writableLength` 有界；（b）心跳延迟 < 1 s；（c）恢复后不一次性倾泻。
3. **真机**：熄屏 10 分钟跑长会话 → 回前台，期望 **0 次重连**；日志里 `connection lost` 与 `signal transport failure` 计数为 0。
   （本轮未做：需真实手机 + 熄屏长跑，见 §7 与 §8.5。）
4. **LAN 直连**：同上，期望 DSH 侧不出现 heartbeat 断链记录。

## 7. 待确认（本文未能从本仓库证明的部分）

- DSH host 心跳判定口径（"连续两个周期无活动"是指**任何入站帧**还是**必须收到 pong**）——需查 host 配置/日志确认，它决定链路 B 的实际临界值（4 s 还是 15 s 保活即可）；
- Android 具体机型的 Doze/OEM 后台策略是否真会挂起本进程（无电池优化白名单，行为因厂商而异）；
- 网关对手机 WS 确实无空闲超时这一点，已按 `vps/gateway.mjs` 全文核对（`server.keepAliveTimeout/requestTimeout` 不作用于 upgraded socket）。

---

## 8. 实施与验证（2026-11-30 完成）

### 8.1 改动清单

**App / Core（1.8.6 / 46）**

| 项 | 位置 | 说明 |
|---|---|---|
| P0-2 关闭无用增量 | `DshArgs.Follow(... assistantStream = false)`、`DshClientOptions.AssistantStream`（默认 false，可显式打开） | 客户端从不渲染 `assistant-stream`，却为整轮运行收流 |
| P0-3 不再因无关 RPC 砍 WS | `DshClient.cs` `SignalAuthFailure`（仅 401/403 触发）；`CallAsync` / 会话摘要两条 HTTP 路径不再 `Abort` mux | 一次 HTTP 抖动不再引发整条重连 |
| P0-4 真活性判定 | `ConnectionLauncher.cs` `KeepAliveTimeout = 45s`（配 15 s ping） | 半开连接 45 s 内判死，不再无限期"已连接" |
| P0-1 后台退订 | `SessionViewModel.SetFollowSuspended` + `PlatformServices.AppForegroundChanged` | 后台立即结束 follow；回前台用一次 snapshot 续订，**不消耗重试预算**。`AppForeground` 默认 **true**（无生命周期上报的宿主视为可见），否则桌面/非 Android 头会永久挂起实时订阅 |
| P2 有界队列 | `LiveQueueMax = 2000` + 溢出即 `ResyncAfterLiveOverflowAsync` | 积压超限不再逐条渲染，直接换快照 |
| P2 `_pending` 修复 | `DrainPendingEvents()` | 首屏就绪前收到的实时事件不再被永久丢弃（此前只 `Clear` 从不 `Add`→渲染） |
| P2 静默缺口 | `MaybeRepairSilentGap(state)`（`state.Cursor - _lastSeq ≥ 3` 且持续 6 s） | "连接着但没数据"能被发现并自动补洞 |

**网关 0.5.0**

| 项 | 说明 |
|---|---|
| 端到端背压 | `WsConnection.bufferedBytes/pauseRead/resumeRead`；`Tunnel.phoneBufferedBytes()`；`applyFlowControl()`：单流过 2 MiB → `ws-pause`，隧道总量过 8 MiB 硬顶 → 暂停读隧道；降回 512 KiB 恢复 |
| 心跳隔离 | `startPhoneHeartbeat()`：每 25 s ping，120 s 无 pong 关闭该手机 WS（此前对手机 WS **无任何超时**） |
| 隧道压缩 | `packWsPayload`/`unpackWsPayload`（deflateRaw，≥1 KiB），`ws-msg` 带 `gz` 标志；`WS_GZ=0` 可关 |
| 能力握手 | 连接器开隧道即发 `hello {version,caps}`；网关只对声明 `backpressure` 的对端启用暂停（旧连接器安全） |
| 观测 | `/__gateway/health` 新增 `gzFrames/gzSavedBytes/phonePingTimeouts/flowControlPauses`；连接上线日志打印 `connector vX caps=[...]` |

**relay 0.7.2**：`tunnel-codec.mjs`（自包含，bundle 不跨包引用）、`hello` 握手、`ws-pause/ws-resume` → `socket.pause()/resume()`、出站 `ws-msg` 压缩（`DSH_RELAY_WS_GZ=0` 可关）。`identity.json` 不动 → remote token 不变。

### 8.2 回归测试

| 层 | 结果 |
|---|---|
| `vps` (`npm test`) | **63 项，0 失败**（新增 `tunnel-codec` 8 项 + `backpressure` 2 项） |
| `relay` (`npm test` / `npm run check`) | **121 项，0 失败**（新增 `tunnel-codec` 6 项） |
| C#（仓库反射 runner） | **295 项，0 失败**（新增 6 项：后台退订×3、默认可见×2、HTTP 失败不中断 mux×1） |

新增的关键回归断言：

- `vps/test/backpressure.test.mjs`：同一份内容/带宽/停顿下，无流控 → 积压 >1 MiB 且心跳延迟 >1 s；按水位暂停 → 积压 ≤512 KiB 且心跳延迟 <1 s。
- `DshClientTests.HttpTransportFailure_DoesNotAbortTheMuxSocket`：两次 HTTP 传输失败后 `LaunchCount` 仍为 1、状态仍 `Connected`、同一 socket 继续可用。
- `SessionFollowSuspendTests`：后台 → 活跃流归零、`FollowRetryCount` 保持 0、不触发 `FollowAbandoned`；回前台 → 重新订阅；连续 3 轮切换仍为 0 重试。

### 8.3 上线与真实验收

| 检查 | 结果 |
|---|---|
| 网关版本 / 隧道 | `0.5.0`、`tunnels=1` |
| 网关 SPKI（手机 pinning） | `b6c690f00e7265e5…21b8` **未变** |
| remote token | `4f8e…0a15` **未变**（`identity.json` 复用） |
| `/connect` | 302 + 1 个 `dsh-auth` cookie |
| `POST /api/session/list` | 200、`ok=true`、427 会话 |
| WS `/api/remote.mux` | 101，`$events` ready 帧正确解析 |
| `scripts/relay-smoke.ps1 -Gateway -IncludeWs` | **SMOKE: PASS**（升级后两次） |
| 连接器能力 | 日志 `connector v0.7.2 caps=[backpressure,gz]` |
| 压缩实测 | `gzFrames=2`、`gzSavedBytes=233,200`：223 KB 实际传输 ≈ 456 KB 原长度，**~2.05×** |
| APK 发布 | `dshremote-1.8.6-46-arm64-release.apk`（34.89 MiB / 36,579,936 B），本地 = VPS = 公网 HTTPS 回读，sha256 `22861fdd4bff…22ac3` 三方一致 |
| relay 包发布 | `dsh-remote-relay-0.7.2.tgz`，sha256 校验一致 |

**部署顺序**：先网关（能解 `gz`），再 relay（会发 `gz`）。反向顺序会让旧网关把 deflate 字节当原文下发，导致流损坏。

### 8.4 回滚开关

- 压缩：网关 `WS_GZ=0`、连接器 `DSH_RELAY_WS_GZ=0`（任一侧关掉即回到纯 base64，双向兼容）。
- 背压：网关 `PHONE_BUFFER_HARD_CAP_BYTES` 调大即等于关闭；连接器不声明 `backpressure` 能力则网关自动不启用单流暂停。
- 心跳：网关 `PHONE_PING_INTERVAL_MS=0` 关闭手机侧 ping。
- App：`DshClientOptions.AssistantStream=true` 恢复旧行为；`KeepAliveTimeout` 可配。

### 8.5 部署环境的已知坑（本次踩到，非产品缺陷）

- `NuGet.config` 曾硬编码 `D:\.nuget\packages`，本机已迁到 `W:\.nuget\packages` → 改为读 `%NUGET_PACKAGES%`。
- SDK 10.0.115 要求 `Microsoft.NET.ILLink.Tasks 10.0.15`，本地缓存只有 10.0.14 且 `NuGet.config` 清空了 nuget.org → 补齐 10.0.15 到缓存后可按 SdkOnly 正常出包（**不要**用 `LinkMode=None` 绕过，产物形态会变）。
- `upload-resource.ps1` 默认 `-TimeoutSec 300`；本机到 VPS 上行实测约 0.4–1 Mbps，34.89 MiB 的 APK 需要 300–700 s，
  用默认值必然踩线（`curl exit 28` 超时，或 `exit 56` 服务端在客户端放弃后关闭）。大包两条可用路径：
  1. `pwsh -File scripts/upload-resource.ps1 -Id dsh-remote -File <apk> -KeepVersions -TimeoutSec 1200`
  2. 直接 `scp` 到 `/opt/dsh-remote/resources/dsh-remote/`（实测 710 s 稳定），再用 HTTPS 回读校验 sha256。
  `release-apk.ps1` 内部固定用默认超时，因此大包建议先 `-NoPublish` 构建，再单独上传。

