# 网关资源分类「文案外置」改造方案

> 日期：2026-12-01｜对象：`vps/`（线上 `/opt/dsh-remote/gateway`，版本 0.5.0）
> 起因：2026-12-01 把 SmartBill 分类说明从「debugsign 测试签名」改成「正式签名 CN=SmartBill」时，
> 因为文案硬编码在 `resources.mjs`，不得不 **改代码 + 重启网关**（重启会短暂中断手机端远程）。
> 本方案的目标是：**以后改这类文案不用改代码、不用重启**。

---

## 1 现状与问题

分类定义在 `vps/resources.mjs:50`，是一个写死的数组：

```js
export const RESOURCE_CATEGORIES = [
  { id: 'dsh-remote', title: 'DSH Remote 客户端',  flavor: 'apk',  description: '…' },
  { id: 'smartbill',  title: 'SmartBill（我的账单）客户端', flavor: 'apk',  description: '…' },
  { id: 'relay',      title: '桌面 Relay 插件包',   flavor: 'file', description: '…' },
  { id: 'docs',       title: '文档资料',            flavor: 'file', description: '…' }
]
```

文案被三处在运行时读取：

| 位置 | 用途 |
|---|---|
| `resources.mjs:321-323` | `GET /__gateway/resources`（JSON 索引）里每个分类的 `title` / `description` |
| `resources-http.mjs:169-171` | 同上，列表分支 |
| `download-page.mjs:132-133` | 下载页 HTML 的卡片标题与说明（`escapeHtml` 后输出） |

**问题**：

1. 改一句说明 = 改源码 + `systemctl restart dsh-remote-gateway`，重启期间手机端远程会断几秒；
2. 文案散落在代码里，非开发者（或另一个 agent）改起来有心理负担；
3. 每次改文案都产生一次源码 diff，和真实功能改动混在 git 历史里（本次就是这样：一个文案改动混进了 `vps/` 的代码提交）。

## 2 目标 / 非目标

**目标**

- 分类的**展示文案**（`title`、`description`）可在服务器上单独编辑，**保存即生效，无需重启**。
- 文件缺失、JSON 写坏、字段超长时**绝不影响网关可用性**，自动回退到代码内置默认值。
- 不改动分类的**结构性属性**：`id`、`flavor`、页面顺序、目录名、保留策略、上传校验——这些仍归代码。
- 对现有 HTTP API 与下载页输出**完全向后兼容**（字段名、结构不变）。

**非目标**

- 不做分类的增删（新增分类仍要改代码 + 重启，因为涉及目录与保留策略）。
- 不做多语言 / i18n。
- 不做运维 UI（命令行改 JSON 足够）。

## 3 方案选型

| 方案 | 做法 | 改文案 | 需要重启 | 评价 |
|---|---|---|---|---|
| A. 环境变量 | 每分类 `SMARTBILL_DESC=...` 写进 `gateway.env` | 改 env | **是**（systemd EnvironmentFile 只在启动时读） | 达不到目的；env 里放中文长文本也难维护 |
| **B. 独立 JSON 文件 + mtime 热加载** | `/etc/dsh-remote/categories.json` | 改 JSON | **否** | ✅ 推荐：最小改动、可回退、与 `config.mjs` 风格一致 |
| C. SQLite / 管理接口 | 存库 + 提供 PATCH 接口 | API 调用 | 否 | 对一个 4 分类的场景过重，还要加鉴权与迁移 |

选 **B**。它与现有 `config.mjs`（`EnvironmentFile` + `loadConfig`）的分工一致：
**结构在代码，文案在文件**。

## 4 详细设计（方案 B）

### 4.1 配置文件

位置：`/etc/dsh-remote/categories.json`（与 `gateway.env` 同目录，天然在备份范围内）。
路径可由 `gateway.env` 的 `CATEGORY_LABELS_FILE` 覆盖，默认值写死在代码里。

格式（**对象按 id 索引，顺序仍由代码决定**）：

```json
{
  "version": 1,
  "categories": {
    "smartbill": {
      "title": "SmartBill（我的账单）客户端",
      "description": "SmartBill 我的账单安卓客户端 APK（universal，正式签名 CN=SmartBill）。安装前请核对 sha256。"
    },
    "dsh-remote": {
      "description": "DSH Remote 安卓客户端 Release 签名 APK（arm64-v8a）。安装前请核对 sha256；只安装自己或维护者构建的包。"
    }
  }
}
```

约定：

- 只写想覆盖的字段：`title` 缺省 → 用代码默认；`description` 同理；
- 未出现在文件里的分类 → 全部用默认值；
- 文件里出现未知 id → 忽略并记一条 warning（防止把 `smartbil` 拼错后静默失效）；
- `version` 目前仅做前向兼容占位。

### 4.2 新模块 `category-labels.mjs`

```js
// 纯函数 + 极轻缓存，不引入依赖
export function applyCategoryLabels (category, labels) {
  const patch = labels?.get(category.id)
  if (!patch) return category
  return {
    ...category,
    title: patch.title ?? category.title,
    description: patch.description ?? category.description
  }
}

export function loadCategoryLabels (filePath, { log } = {}) {
  // 读文件 → JSON.parse → 校验；任何问题都返回空 Map（= 全默认）
}
export function currentCategoryLabels (filePath, { log } = {}) {
  // fs.statSync(mtimeMs) 未变 → 复用上次结果；变了 → 重新 load
  // 解析失败时保留上一次成功的结果（避免编辑中途保存被读到半截）
}
```

校验规则（超限即忽略该项并 warning，不抛错）：

| 字段 | 规则 |
|---|---|
| `title` | 非空、≤ 60 字符、不含控制字符 |
| `description` | 非空、≤ 300 字符、不含控制字符 |
| 整体 | 单文件 ≤ 64 KB（防御性上限） |

### 4.3 接线（3 个渲染点，各 1 行）

| 文件 | 改法 |
|---|---|
| `resources.mjs:321` | `const view = applyCategoryLabels(category, labels)`，随后用 `view.title/description` |
| `resources-http.mjs:169` | 同上（该处已拿到 `category`，取 labels 后合并） |
| `download-page.mjs:132` | 同上 |

`RESOURCE_CATEGORIES`、`CATEGORY_BY_ID`、`categoryById()` **保持不变**，仍是结构真相来源；
`flavor`、排序、保留策略、上传校验全部不受影响。

### 4.4 热加载语义

- 每次渲染下载页 / 索引时做一次 `statSync`（微秒级），`mtimeMs` 变化才重新解析；
- 用 `tmp + rename` 原子写（编辑器/脚本改完再写入），避免读到半截文件；
- 解析失败 → 继续用上一次成功结果（首次失败则用默认值），并在日志里打印**一次**错误（不刷屏）。

### 4.5 改动清单（预估 ~120 行）

```
vps/category-labels.mjs        新增（约 80 行：读取/校验/缓存/合并）
vps/config.mjs                 +10 行：categoryLabelsFile = envString('CATEGORY_LABELS_FILE', '/etc/dsh-remote/categories.json')
vps/resources.mjs              +6/-4 行：导出 labels 取用点，3 处渲染接入
vps/resources-http.mjs         +4/-2 行
vps/download-page.mjs          +4/-2 行
vps/README.zh.md               文档：分类文案在哪改、如何生效
/etc/dsh-remote/categories.json  首次部署时按当前线上文案生成（保证零视觉变化）
```

## 5 实施步骤（可回滚）

1. **备份**：`cp -a /opt/dsh-remote/gateway /root/backup-gateway-$(date +%Y%m%d-%H%M%S)`（本次已有 `…-170114` 可用）。
2. **落地代码**：新增 `category-labels.mjs`，三处接线，`node --check` 每个改动文件。
3. **生成配置文件**：用当前线上的 4 条文案生成 `/etc/dsh-remote/categories.json`（首版与代码默认值**逐字一致**）。
4. **重启一次**（仅这一次，因为要加载新模块）：`systemctl restart dsh-remote-gateway`。
5. **验收**（见 §6）：重点确认下载页文案与改前**逐字相同**、索引字段不变、上传/删除/保留策略不受影响。
6. **验证热更新**：只改 `categories.json` 里 smartbill 的 `description`，**不重启**，刷新下载页应立刻变化；再把文件改回。
7. **回滚方式**（任选其一，均不需改代码）：
   - 删除 `/etc/dsh-remote/categories.json` → 自动回退代码默认值（mtime 检测到文件消失）；
   - 或在 `gateway.env` 里把 `CATEGORY_LABELS_FILE` 指向一个不存在的路径 → 同样回退默认值；
   - 代码级回滚：从 `/root/backup-gateway-*` 拷回并重启。

> ⚠️ 注意：`gateway/` 目录是**线上直接运行的代码**，改文件即生效（除非改了模块结构需重启）。
> 因此第 2 步完成后、重启前，先 `node --check`；模块新增必须重启才会被 import。

## 6 验收清单

| # | 场景 | 期望 |
|---|---|---|
| 1 | 首次部署（JSON 与默认值相同） | 下载页 HTML 与改前**逐字一致**（可用 `diff` 抓取前后快照）；索引 4 个分类的 `title/description` 不变 |
| 2 | 改 `description` 后不重启 | 下一次请求即生效（≤ 1 次刷新） |
| 3 | JSON 语法错误 | 页面显示**上一次成功**的文案；`journalctl` 有一条错误日志；服务不崩 |
| 4 | 文件被删除 | 回退代码默认值；无 500 |
| 5 | 未知 id（`smartbil`） | 忽略并 warning，其余分类正常 |
| 6 | `description` 超 300 字符 | 忽略该项 → 用默认值 + warning |
| 7 | 上传 / 删除 / `keepVersions` | 行为不变（`resources-http.mjs` 只改渲染分支，不动写入分支） |
| 8 | `/__gateway/health`、`/__gateway/identity` | `ok=true`、`resourceCategories` 计数不变 |
| 9 | 手机端远程 | 仅第 4 步重启时有秒级中断，事后 `tunnels≥1` |

## 7 风险与工作量

| 项 | 评估 |
|---|---|
| 风险 | **低**。纯展示层；写入/鉴权/保留策略不动；失败一律降级到默认值 |
| 主要风险点 | ① 忘了 `node --check` 就重启导致进程起不来（已有备份可秒回滚）；② 文件权限导致读不到（属降级路径，只影响文案） |
| 工作量 | 代码 ~120 行 + 部署验证 ≈ **2 小时**（含验收清单跑一遍） |
| 部署次数 | 本次 1 次重启；**此后改文案 0 次重启** |

## 8 可选后续（不在本次范围）

1. 小工具 `categoryctl`：`categoryctl set smartbill.description "…"`（原子写 + 校验 + 立即生效），避免手写 JSON 出错。
2. 把 `flavor`、页面顺序也外置（需要更严格的校验，且与保留策略耦合，收益低）。
3. 若将来分类变多，再把文案迁到 `resources/` 同级的 `categories.json` 并纳入部署脚本（`scripts/deploy-gateway.ps1`）一起下发。

---

## 附：与本次手工改动的关系

2026-12-01 已经把 `resources.mjs:61` 的说明改成「正式签名 CN=SmartBill」并重启验证过。
本方案落地后，那条文案会成为 `categories.json` 的初始值，代码里的默认值保留作为兜底。

---

## 9 落地记录（2026-12-01）

**状态：已实现并上线**（网关 0.5.0，代码见 `vps/`，测试 84 项全绿其中新增 15 项）。

改动文件：

| 文件 | 内容 |
|---|---|
| `vps/category-labels.mjs` | 新增（约 190 行）：解析 / 校验 / mtime 缓存 / 合并，任何失败路径降级 |
| `vps/resources.mjs` | `scanCategories()` 接入文案覆盖（**下载页、JSON 索引、`identity` 共用这一个出口**）；`smartbill` 内置默认文案同步为正式签名版 |
| `vps/config.mjs` | 新增 `categoryLabelsFile`（`CATEGORY_LABELS_FILE`，默认 `/etc/dsh-remote/categories.json`） |
| `vps/package.json` | `files` 与 `check`/`test` 脚本纳入新模块与测试 |
| `vps/test/category-labels.test.mjs` | 新增 15 个用例（解析/容错/热加载/缓存/合并/`scanCategories` 集成） |
| `vps/README.zh.md` | 新增「分类文案外置」小节 + 环境变量表一行 + 分类表文案修正 |

服务器侧：

- `/etc/dsh-remote/categories.json`（644）已按线上现有文案生成；
- 部署前整目录备份 `/root/backup-gateway-20261130-181639`；
- 重启一次后，`/__gateway/resources` 的四个分类 `title/description` 与基线**逐字一致**。

线上验证（`ActiveEnterTimestamp` 全程未变 = 没有重启）：

| # | 操作 | 结果 |
|---|---|---|
| 1 | 把 `categories.json` 的 smartbill 说明改成测试文案 | 下一次请求立即生效 ✅ |
| 2 | 写入非法 JSON | 页面继续显示**上一次成功**的文案；`journalctl` 只有 **1 条** `[category-labels] … invalid JSON`，服务不崩 ✅ |
| 3 | 删除 `categories.json` | 回退**内置默认**（已是正式签名文案）✅ |
| 4 | 恢复文件 | 回到文件内容 ✅ |
| 5 | 写入链路冒烟：`PUT` 一个 docs 文件 → 索引出现 → `DELETE` | 上传/删除/保留策略行为不变 ✅ |
| 6 | `health` / `identity` / 下载页 | `ok=true`、`tunnels=1`、分类计数不变 ✅ |

结论：以后改下载页文案 = 编辑 `/etc/dsh-remote/categories.json`（原子写），**无需改代码、无需重启**。
