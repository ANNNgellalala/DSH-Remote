# 会话状态 · 手机端 UI 方案（草图见 docs/design/session-states/）

> 配合 [session-states.md](session-states.md) 阅读：那边定义**状态语义与数据来源**，这里只解决**怎么画**。
> 前提约束：列表行已经很满，没有垂直空间可加。

![现状与方案](design/session-states/before-after.png)

## 1. 空间盘点：一行到底还剩多少

现有行（`SessionsView.axaml:115-159`）在 411dp 宽屏上：

```
┌─ ArcSwipeActions  padding 14 ─────────────────────────────┐  行高 71dp
│  ┌ 标题 16sp/22       ──────────────┐  ┌ 徽标 Auto ┐       │  ← Row0
│  └ 路径 12sp/17 ──────┘  └ 模型 · 时间 Auto ┘             │  ← Row1 +4dp 间距
└───────────────────────────────────────────────────────────┘
```

| 区域 | 现状 | 可借用性 |
|---|---|---|
| 垂直方向 | 14 + 22 + 4 + 17 + 14 = 71dp，两行文字已满 | **不可加行**；加一行 = 全部卡片变高，一屏少 1.5 个会话 |
| 左内边距 | 14dp 纯空白，没有任何内容 | ★ **唯一完全空闲的区域** |
| Row0 右 | 徽标槽，只有「运行中」在用 | 可复用（空闲时宽度为 0） |
| Row1 右 | `模型` + `时间`，右对齐 | 可复用（时间本来就在） |
| 标题 | `*` 列，可截断 | 只能牺牲，不能增加 |

结论：**能动的只有"左内边距"和"两个既有右侧槽位"**。任何"再加一个角标/再加一行"的方案都会直接吃掉列表密度。

## 2. 设计原则

1. **复用，不新增**：四个信息通道全部落在已有元素上，行高 71dp 不变。
2. **最坏情况 = 现状**：未读行不占徽标宽度，只有「待审批/失败」才占用（今天「运行中」本来就占）。所以标题列宽度**不会比现在更窄**。
3. **颜色不是唯一线索**：每条状态至少有一个**形状/字重/文字**维度的冗余（色盲、灰度屏、强光下都能分辨）。
4. **状态色只出现在三处**：左轨、徽标、时间。绝不整行染色——整行底色会让列表变成红绿灯。

## 3. 四个通道

![一行里的四个通道](design/session-states/anatomy.png)

| 通道 | 位置 | 尺寸 | 成本 |
|---|---|---|---|
| ① 左轨 | 卡片左侧，原 14dp 内边距内 | 3 × 26dp，圆角 1.5 | **0dp**（内边距 14 → 6+3+5，标题起点仍是 14） |
| ② 徽标 | Row0 右，现有徽标槽 | 高 20dp，文字 11sp | 0dp（空闲时为 0 宽） |
| ③ 时间 | Row1 右，现有时间位 | 6dp 圆点 + 12sp | 0dp（时间本来就在） |
| ④ 标题 | Row0 | 字重 Medium → SemiBold | 0dp |

改动只有一处布局变化：`ArcSwipeActions Padding="14"` → `Padding="6,14,14,14"`，行内 Grid 变 `ColumnDefinitions="3,5,*,Auto"`。

## 4. 状态 → 视觉

![五种状态](design/session-states/states.png)

| 状态 | ① 左轨 | ② 徽标 | ③ 时间 | ④ 标题 | 冗余线索 |
|---|---|---|---|---|---|
| **运行中** | 绿 `ArcSuccess` | `● 运行中`（现有） | 灰 常规 | Medium | 点 + 文字 |
| **待审批/待回答** | 琥珀 `ArcWarning` | `● 待审批` / `● 待回答` | 灰 常规 | Medium | 点 + 文字 |
| **完成未读** | 紫 `ArcAccent` | *不占* | **紫 + 加粗 + 前置圆点** | **SemiBold** | 3 条 |
| **失败未读** | 红 `ArcDanger` | `● 失败` | **红 + 加粗 + 圆点** | **SemiBold** | 4 条 |
| **已读空闲** | 不画 | 不占 | 灰 常规 | Medium | — |

三个刻意的取舍：

- **完成未读不给文字徽标**。跑完是常态（一次回来可能 5 条），给每条加「完成」两个字的徽标，标题会被挤掉 50dp，得不偿失。紫色左轨 + 加粗标题 + 紫色时间已经足够扫读，行为上和邮件未读一致。
- **待审批压过运行中**。两者同时成立时只显示琥珀徽标：正在等你的会话，"我要你审批"比"它在跑"更有信息量。
- **失败给三重冗余**。失败是少数、且必须看见，多花一个徽标宽度值得。

## 5. 列表头与工作区选择器

```
现状：  12 个会话 · 1 个运行中
方案：  12 个会话 · 1 个运行中 · 2 个待查看 ›      ← 后半段是按钮（筛选/置顶）
```

选择器行（`SessionsView.axaml:17-41`）现在是 `标题 | 数量 | 绿点`，改为 `标题 | 数量 | 状态点 | 未读药丸`：

```
DSHRemote            12 ●  ●2        ← 绿点=有运行，紫药丸=2 条待查看
```

- 两者同时存在时并排显示（绿点在前），互不替代——"有在跑的"和"有没看的"是两个问题。
- 药丸只在未读 > 0 时出现，为 0 时布局与今天完全一致。

## 6. XAML 落点

行模板（替换 `SessionsView.axaml:115-159` 的 Grid 部分）：

```xml
<media:ArcSwipeActions Padding="6,14,14,14" ...>
  <Button Classes="session-row" Command="{Binding OpenCommand}" CommandParameter="{Binding}">
    <Grid ColumnDefinitions="3,5,*,Auto" RowDefinitions="Auto,Auto" RowSpacing="4">

      <!-- ① 状态轨：落在原内边距里，Idle 时整列空白 -->
      <Border Grid.RowSpan="2"
              Classes="state-rail"
              Classes.running="{Binding IsRunning}"
              Classes.pending="{Binding IsPendingInput}"
              Classes.finished="{Binding IsUnreadFinished}"
              Classes.failed="{Binding IsUnreadFailed}"
              IsVisible="{Binding HasAnyState}" />

      <!-- ④ 标题（未读加粗） -->
      <TextBlock Grid.Column="2" Text="{Binding Title}"
                 Classes="arc-body session-title"
                 Classes.unread="{Binding IsUnread}" ... />

      <!-- ② 徽标槽：仅运行中 / 待审批 / 失败占用 -->
      <acc:ArcBadge Grid.Column="3" Content="{Binding StateBadgeText}"
                    Tone="{Binding StateBadgeTone}" Dot="True"
                    IsVisible="{Binding HasStateBadge}" Margin="8,0,0,0" />

      <TextBlock Grid.Row="1" Grid.Column="2" Text="{Binding CwdText}" Classes="arc-caption" ... />

      <StackPanel Grid.Row="1" Grid.Column="3" Orientation="Horizontal" Spacing="8" ...>
        <Border Classes="unread-dot" IsVisible="{Binding IsUnread}" />   <!-- ③ -->
        <TextBlock Classes="arc-caption" Classes.unread="{Binding IsUnread}"
                   Text="{Binding UpdatedText}" />
        <TextBlock Classes="arc-caption session-model" Text="{Binding ModelText}" ... />
      </StackPanel>
    </Grid>
  </Button>
</media:ArcSwipeActions>
```

样式（加在 `AppStyles.axaml` 的 `Border.running-dot` 旁边，`:174-183`）：

```xml
<Style Selector="Border.state-rail">
  <Setter Property="Width" Value="3" />
  <Setter Property="Height" Value="26" />
  <Setter Property="CornerRadius" Value="1.5" />
  <Setter Property="VerticalAlignment" Value="Center" />
  <Setter Property="Background" Value="{DynamicResource ArcAccent}" />
</Style>
<Style Selector="Border.state-rail.running"><Setter Property="Background" Value="{DynamicResource ArcSuccess}" /></Style>
<Style Selector="Border.state-rail.pending"><Setter Property="Background" Value="{DynamicResource ArcWarning}" /></Style>
<Style Selector="Border.state-rail.failed"><Setter Property="Background" Value="{DynamicResource ArcDanger}" /></Style>
<!-- finished 用默认的 ArcAccent，不重复声明 -->

<Style Selector="Border.unread-dot">
  <Setter Property="Width" Value="6" /><Setter Property="Height" Value="6" />
  <Setter Property="CornerRadius" Value="9999" />
  <Setter Property="Background" Value="{DynamicResource ArcAccent}" />
  <Setter Property="VerticalAlignment" Value="Center" />
</Style>
<Style Selector="TextBlock.arc-caption.unread">
  <Setter Property="Foreground" Value="{DynamicResource ArcAccent}" />
  <Setter Property="FontWeight" Value="SemiBold" />
</Style>
<Style Selector="TextBlock.session-title.unread">
  <Setter Property="FontWeight" Value="SemiBold" />
</Style>
```

`IsVisible` 由 VM 绑定（不要用 Style 设 `IsVisible`，本地绑定会覆盖样式，行为容易失控）。

## 7. 可访问性与边界

**对比度**（Arc 暗色 + Violet 强调）：紫 `#a78bff` 在卡片底 `#1f1f1f` 上 ≈ **7.4:1**，绿 ≈ 9:1，琥珀 ≈ 10:1，红 `#ff9386` ≈ 7:1 —— 均超过 WCAG AA 的 4.5:1。

**TalkBack**：行加 `AutomationProperties.Name`，形如 `会话：修复会话列表未读状态，完成未读，3 分钟前`，否则读屏用户拿不到颜色信息。

**窄屏（<360dp）**：现有 `.narrow` 样式已经隐藏模型名；左轨 3dp 不受影响。标题 `MaxLines=1` + 尾部截断保持不变。

**字体放大 200%**：标题 16→32sp 时行高由内容撑开（现有 `RowDefinitions="Auto,Auto"` 已支持），徽标是 `Auto` 列会自动让位，左轨固定 26dp 居中——不会破版，只会更高。

**横屏 / 平板**：卡片变宽，右侧信息更宽松，无需额外规则。

**动效（可选，P1.5）**：运行中左轨 2s 呼吸（Opacity 1 ↔ 0.55）；从「运行中」翻成「完成未读」时左轨颜色 200ms 渐变。不要做位移/缩放动画——列表滚动时会很吵。

## 8. 被否掉的备选

| 方案 | 为什么不用 |
|---|---|
| 右侧加未读圆点（邮件风） | 时间本来就占着右侧，加第二个点会和「运行中」徽标抢位置，且宽屏/窄屏对齐都会抖 |
| 每条状态都给文字徽标（`完成`/`失败`/`等待`） | 未读一多，标题被挤到 6 个字；违反"最坏情况=现状" |
| 整行底色（未读 = 深紫底） | 列表变红绿灯；深色主题下大面积色块也会降低文字对比度 |
| 在行下方加第三行小字（`14:32 完成`） | 行高 71 → 88，一屏少 1.5 个会话，直接违背约束 |
| 左轨改为整行 3dp 通高 | 视觉上像卡片描边，未读多时形成"彩色边栏"，太吵；26dp 的短轨更像标记 |

## 9. 验收（像素级）

| 检查 | 方法 | 期望 |
|---|---|---|
| 行高不变 | 截图量卡片高度 | 71dp（±1） |
| 标题起点不变 | 量标题左边缘 | x=14（与现状一致） |
| Idle 行零标记 | 像素采样 | 左轨区域无彩色像素 |
| 未读行不被徽标挤压 | 展示 12 字标题 | 不截断；同会话跑完前后标题宽度不变 |
| 对比度 | 取色计算 | 全部 ≥ 4.5:1 |
| 大字体 | 系统字体 200% | 无重叠、无裁切 |
| 选择器 | 有运行 + 有未读 | 绿点与紫药丸并排，计数不被换行 |
| 失败行配色一致 | 截图取色 | 时间点与时间同为 `ArcDanger` |

对应自动化：`app/tests/DshRemote.App.Tests/SessionStateProjectionTests.cs` 断言 VM 侧的 `IsUnread`/`StateBadgeText`/`UnreadCount`；
像素断言沿用 `docs/evidence/v129-*` 那套截图采样脚本（`_scratch/` 里已有先例）。

## 10. 实施顺序

1. VM 暴露 `IsUnreadFinished` / `IsUnreadFailed` / `IsPendingInput` / `HasStateBadge` / `StateBadgeText` / `StateBadgeTone`（不碰 XAML 即可单测）。
2. 加样式 + 改行模板（`Padding` + Grid 列）。
3. 选择器药丸 + 列表头计数。
4. 截图对比 `docs/design/session-states/before-after.png` 验收。

> 草图由 [`docs/design/session-states/mock.py`](design/session-states/mock.py) 生成，颜色直接取自 Arc 调色板
> （OKLCH → sRGB），不是手调的近似色；改完真实 UI 后可以用同一份数据重渲染做像素对照。
> 真实截图由 [`scripts/capture-ui-screenshot.ps1`](../scripts/capture-ui-screenshot.ps1) 抓取（状态树隔离到
> scratch 目录，`-ResetState` 得到冷启动画面）。

## 11. 已实现 · 真机界面截图（2026-12-01）

下面是**真实运行结果**（桌面头 `--demo`，1024×800 窗口，非草图），用来对照第 1 节的 before/after：

| 运行中 | 失败未读 |
|---|---|
| ![运行中](design/session-states/app-running.png) | ![失败](design/session-states/app-failed.png) |

| 完成未读（徽标槽空着） | 「只看待查看」跨工作区 |
|---|---|
| ![完成](design/session-states/app-finished.png) | ![筛选](design/session-states/app-filter.png) |

对照要点：

- **运行中**：绿轨 + `● 运行中`，与改动前完全一致（徽标槽本来就属于它）。
- **失败未读**：红轨 + `● 失败` + 红点红字时间；标题 SemiBold。
- **完成未读**：紫轨 + 加粗标题 + 紫点紫字时间，**徽标槽空着** —— 标题没有被挤窄。
- **筛选**：头部 `3 个待查看 · 全部工作区` + `显示全部`，行来自三个不同工作区。

### 11.1 与设计稿的两处偏差（已按实测修正）

1. **「待查看」改成跨工作区**。原方案的计数/筛选只作用于当前工作区；实测发现跑完的会话常在别的
   工作区（截图里 3 条分布在 3 个工作区），按工作区过滤会让人以为"没有未读"。现在：
   头部入口 = 全局未读数，点击后列出**所有工作区**的未读行（按 `updatedAt` 倒序）；
   工作区选择器上的药丸仍只表示该工作区自己的未读数。
2. **完成未读的圆点颜色跟随状态**。失败行的时间点是红的（`Border.unread-dot.failed`），
   否则会出现"紫点 + 红字"的混色。

### 11.2 实测到的实现细节

- `ArcSwipeActions Padding="6,14,14,14"` + `Grid ColumnDefinitions="3,5,*,Auto"`：
  左轨落在原来 14dp 内边距里，**标题起点仍是 x=14**。
- `FontWeight` 直接绑定 VM 的 `TitleFontWeight`（`Medium`/`SemiBold`），不用样式类覆盖，
  避免与 `.arc-body` 的样式优先级纠缠。
- 时间点与时间是同一个横向 `StackPanel`（`Spacing=5`），模型名在它左边（`Spacing=6`）——
  窄屏隐藏模型名（`.narrow`）时，时间点仍然贴着时间。
- 行按钮带 `AutomationProperties.Name="{Binding AutomationName}"`，读屏输出
  「标题，完成未读，3 分钟前」。

### 11.3 列表页轮询

`MainViewModel.UpdateListPolling()`：仅在「已连接 + 列表页 + 前台」时每 30 s 刷新一次，
用 `BuildShapeSignature` 判断行集合是否变化——没变就**原地更新**（滚动位置与选择器不动），
变了才整表重建。离开列表页/进聊天/退后台立即停表。

**固定开启，不提供设置开关**（产品决定）：状态提示的价值就在于"不用管它也知道"，默认关闭等于没做；
代价有界——只在列表页前台跑，一次紧凑列表约 7 KB（网关 gzip 后），切页即停。
