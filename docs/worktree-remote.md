# 工作树（Worktree）适配：L1 只读可见 + L2 新建目标选择

桌面 DSH 安装 `@cerbur/clutch-dsh-worktree` 后，同一 Workspace 的会话可以跑在不同的 Git
worktree 里（会话的 `workspaceId` 不变，cwd 变成 worktree 目录，插件 sidecar 记录
`sessionId → worktreeId` 绑定）。手机端此前只能看到"会话属于哪个 Workspace"，看不到它实际在哪个
checkout，也无法在 worktree 中新建会话；本适配补齐这两点。

**不做**：附加根（multi-root-workspace）相关功能；worktree 的创建、导入、清理、删除、分支切换。

## 1. 范围与交互

| 层级 | 能力 | 状态 |
|---|---|---|
| **L1** | workspace 内显示 worktree 数量；会话行与聊天头显示「工作树 · 分支」；插件缺失时按 cwd 显示「非主目录」 | 已实现 |
| **L2** | 「新建会话位置」选择器：主目录 / 某个可用 worktree；调用插件自己的创建事务；**在手机上新建 worktree** | 已实现 |
| 非目标 | 手机端导入/清理/删除 worktree、改附加根、改权限 | 不做 |

截图：[列表](design/worktree/list-worktree.png)、[新建对话框](design/worktree/create-dialog.png)、[聊天头](design/worktree/chat-header.png)（桌面 `--demo`，演示数据）。

## 2. 桌面插件的远程契约

插件把 Host 能力投影成 Typert Remote 命名空间 `worktreeManager`（`super(ctx, 'worktreeManager')`，
36 个 `@Remote` 方法）。语义与字段以 `@cerbur/clutch-dsh-worktree` 0.1.44（sidecar schema 7）为准。

请求统一是 `POST /api/worktreeManager/<method>`，`payload.args` 只有一个 `input`：

```jsonc
// readWorkspaceNavigation
{"args":{"input":{"workspaceId":"ws-uuid"}}}
// createWorktreeSession（requestId 是同一次用户操作的幂等键）
{"args":{"input":{"workspaceId":"ws-uuid","worktreeId":"wt_…","requestId":"<uuid>"}}}
// listBranches / fetchRemoteBranches
{"args":{"input":{"workspaceId":"ws-uuid"}}}
// createWorktree（branch 是基线分支；newBranch 是新本地分支）
{"args":{"input":{"workspaceId":"ws-uuid","branch":"refs/heads/main","newBranch":"dsh/1a2b3c4d"}}}
```

响应是两层结果信封：

```jsonc
// 成功：RemoteResult<WorktreeRemoteResult<T>>
{"ok":true,"value":{"ok":true,"value":{…}}}
// 领域失败：保留插件错误码（例如 WORKTREE_FORGE_UNAVAILABLE）
{"ok":false,"error":{"code":"…","message":"…","details":{}}}
// 或内层 {"ok":false,"error":{…}}
```

`readWorkspaceNavigation` 返回 `worktrees[]`、`bindings[]`（`status: active|detached`）、`gitState`
（本身是一个 `{ok,value}` 结果，非 Git 仓库时为 `ok:false`）和可选的 `checkout`。

远程可达性：手机是 owner Peer，DSH 的 remote-access 对 owner 直接放行；relay 对
`/api/worktreeManager/*` 与其它 `/api` 请求一样原样透传，**relay 无需新增端点**。

## 3. 手机端行为

### 3.1 只读可见（L1）

- `MainViewModel` 在列表重建/切换 Workspace 后读取一次 `readWorkspaceNavigation`（每 Workspace 一条
  请求，4 s 超时，20 s TTL），把结果应用到 `WorkspaceGroupViewModel`：
  - 只保留 `status=active`、未完成磁盘清理的 worktree 作为"可新建"目标；
  - 绑定优先、cwd 兜底地把 `sessionId` 映射到 worktree；
  - 会话行与聊天头显示「工作树 · <分支>」，tooltip 显示完整路径。
- **无插件降级**：`_client` 不实现 `IWorktreeClient`、HTTP 404、或插件返回非 Git 领域错误时，不显示
  worktree 目标；只要 `session.cwd` 与 Workspace 路径不同，仍然显示「非主目录」。因此旧桌面/未装插件
  的机器也能获得"这不是主目录"的最低限度提示。
- 插件返回的 `WORKSPACE_NOT_GIT_REPOSITORY` / `GIT_NOT_INSTALLED` / `SIDECAR_*` 等领域码视为
  "该 Workspace 没有可用 worktree"，不会把整个功能判成不可用。

### 3.2 新建目标选择（L2）

- 有可用 worktree 时，列表工具栏出现「新建会话位置」选择器（主目录 + 每个 worktree 分支）；主目录是
  默认项，切换 Workspace 后保留该 Workspace 上次的选择。
- 选择 worktree 时调用 `worktreeManager/createWorktreeSession`，**不**使用 `session/create { cwd }`：
  worktree 会话需要插件的 Forge 目录覆盖和 `bindSession` 事务，裸 `cwd` 创建不会产生绑定。
- `requestId` 由 App 生成并在传输失败重试时复用；插件按 requestId 去重（Host 生命周期内），避免一次
  点击产生两个会话。领域拒绝（Forge 未开、状态冲突等）会丢弃 requestId，下次点击重新开始。
- **部分成功**：插件可能返回 `{sessionId, bound:false, retryCreation}`。这时仍然打开已创建的会话，同时
  在错误条说明"会话已创建，但未进入工作树"；`retryCreation=true` 时提示可再点一次。
- **Forge 未启用**（`WORKTREE_FORGE_UNAVAILABLE`）：提示到桌面
  「插件 → 实验性插件 → Change requests & worktrees」启用；手机不自动开启 Forge。
- 空白会话复用按目标隔离：主目录的空白会话不会被 worktree 目标复用（反之亦然），避免把草稿带进
  另一个 checkout。

### 3.2.1 新建工作树

- 工具栏「＋ 工作树」打开页内对话框（不是 Popup，避免 Android 弹层卡死）：基线分支选择器（本地 +
  已获取的远端分支，远端分支显示 `origin/main`）、新分支名（默认 `dsh/<8 hex>`）、「获取远端分支」。
- 基线默认为当前分支；「获取远端分支」调用 `worktreeManager/fetchRemoteBranches`（桌面端联网，30 s 超时）。
- 「创建并新建会话」依次调用 `worktreeManager/createWorktree`（`branch` 传基线分支的 ref，
  `newBranch` 传新分支名）和 `createWorktreeSession`，然后刷新导航、选中新 worktree 并打开会话。
- 分支名在手机端先做保守校验（空格、`..`、`//`、`~^:?*[\`、`.lock` 结尾等），同名本地分支直接拒绝；
  插件仍会做最终校验（`WORKTREE_BRANCH_CONFLICT` 等）。
- 失败不会留下半成品 UI：对话框保持打开并显示可操作的原因；worktree 已创建但会话创建失败时，
  worktree 与目标保留，可直接再点「＋ 新建会话」。

### 3.3 边界

- 手机只调用只读方法 + `createWorktreeSession` + `createWorktree`；`removeWorktree`/`cleanWorktree`/
  `adoptWorktreeBranch` 等破坏性方法不进入 UI，也不携带 `mutationToken`。
- 归档仍然只归档会话，不触碰 worktree 生命周期；worktree 的空组/清理留在桌面。
- 插件是 0.1.x、sidecar schema 7：方法/字段变化时按"未知字段忽略、缺少能力即隐藏"处理；UI 不依赖
  `mainInstructions`、`activity`、`mutationToken` 等可选字段。

## 4. 实现位置

| 层 | 文件 |
|---|---|
| Core 契约 | `app/src/DshRemote.Core/WorktreeContracts.cs`（`IWorktreeClient`、DTO） |
| Core 调用/解析 | `DshClient.Worktree.cs`、`Protocol/WorktreeParsing.cs`、`Protocol/DshArgs.cs` |
| App 模型 | `WorkspaceGroupViewModel`（worktree/目标/标签）、`SessionListViewModel`、`SessionViewModel`、`SessionTargetViewModel` |
| App 编排 | `MainViewModel.RefreshWorktreesAsync` / `CreateSessionInGroupAsync` / `CreateWorktreeSessionAsync` / `CreateWorktreeAndSessionAsync` |
| UI | `SessionsView.axaml`（工作树徽标、目标选择、新建对话框）、`ChatView.axaml`（会话头徽标） |
| 演示数据 | `DemoDshClient`（`ws-demo-arc` 一个 worktree + 分支目录，供 `--demo` 截图/回归） |

## 5. 验证

- `DshRemote.Core.Tests`：202/202（`WorktreeClientTests` 11 条：`input` 包裹、两层信封、
  `gitState.ok=false`、领域错误码保留、404 → `endpoint-unavailable`、创建参数/部分成功、输入校验、
  分支列表/远端 fetch、`createWorktree` 参数与记录解析）。
- `DshRemote.App.Tests`：172/172（`WorktreeFlowTests` 9 条：标签/目标、无插件 fallback、
  创建调用、传输失败复用 requestId、Forge 提示、部分成功提示、新建对话框默认值/创建链路/
  分支冲突/非法分支名）。
- Desktop（含 XAML 编译）0 warning 0 error；`--demo` 实拍见 `docs/design/worktree/`。
- **发布**：`dist/apk/dshremote-1.11.0-54-arm64-release.apk`（36,674,144 B / 34.98 MiB，versionCode 54，
  sha256 `da949566…11ea`，证书 `CN=DSH Remote` / `b6a3ed41…`）；直链
  <https://remotedsh.duckdns.org:9443/__gateway/resources/dsh-remote/dshremote-1.11.0-54-arm64-release.apk>；
  上传 HTTP 201，网关回读 sha256 一致。上一版 1.10.0-53（仅有已有工作树的目标选择）仍保留在网关。

**尚未验证**：真实桌面插件的 live 调用（本机 relay 未在本次会话监听 8443）。发布前应按
`docs/relay-config.md` 起 relay，用手机或 `curl` 直接调用一次
`worktreeManager/readWorkspaceNavigation`、`createWorktree` 与 `createWorktreeSession`，确认 owner 放行与
输入包裹在真实网关下成立。

## 6. 后续

1. 后续版本沿用同一发布流程（`D:\keys\build-release-dshremote.ps1 -DisplayVersion … -VersionCode … -Publish`），并在 README 补记录。
2. 真机验收：workspace 切换、worktree 徽标、目标选择、新建对话框、Forge 未启用提示、部分成功提示。
3. 若插件后续提供稳定的"会话创建目标"查询/创建 API，可去掉对 `readWorkspaceNavigation` 具体字段的依赖。
