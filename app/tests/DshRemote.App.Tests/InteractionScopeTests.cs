using System.Reflection;
using DshRemote.App.ViewModels;
using DshRemote.Core;
using Xunit;

namespace DshRemote.App.Tests;

/// <summary>
/// Interaction attribution: the <c>$events</c> waterfall is process-wide, but a card must only ever render in
/// the session that produced it. These tests pin the hub rules (no fallback, subagent → parent, inbox
/// grouping, immediate cancellation) without needing a device.
/// </summary>
public sealed class InteractionScopeTests
{
    private static SessionSummary Session(
        string sessionId,
        string? title,
        string? parentSessionId = null,
        string? origin = null)
        => new(
            SessionId: sessionId,
            Title: title,
            Cwd: @"D:\Code\demo",
            Model: "deepseek-v4",
            Running: false,
            AgentAvailable: true,
            Blank: false,
            UpdatedAt: 1,
            LastPromptAt: 0,
            ParentSessionId: parentSessionId,
            Origin: origin);

    private static InteractionHub HubWith(params SessionSummary[] sessions)
    {
        var hub = new InteractionHub();
        hub.UpdateSessionCatalog(
            sessions.ToDictionary(session => session.SessionId, StringComparer.Ordinal),
            sessions.ToDictionary(
                session => session.SessionId,
                _ => (string?)"测试工作区",
                StringComparer.Ordinal));
        return hub;
    }

    private static string Approve(
        InteractionHub hub,
        string sessionId,
        string toolName = "pwsh",
        DateTimeOffset? expiresAt = null)
    {
        var requestId = "appr-" + Guid.NewGuid().ToString("N")[..8];
        Invoke(hub, "OnApproval", new DshApprovalRequest(
            RequestId: requestId,
            SessionId: sessionId,
            ToolName: toolName,
            CallId: "call_1",
            Reason: "raw reason",
            DisplayReason: "需要写入工作区外的文件",
            ArgumentsJson: "{\"command\":\"Remove-Item\"}",
            ExpiresAt: expiresAt));
        return requestId;
    }

    private static string Ask(InteractionHub hub, string sessionId)
    {
        var requestId = "qs-" + Guid.NewGuid().ToString("N")[..8];
        Invoke(hub, "OnQuestion", new DshQuestionRequest(
            RequestId: requestId,
            SessionId: sessionId,
            Questions: new[]
            {
                new DshQuestionItem("q1", "继续还是停止？", new[] { "继续", "停止" }, Detail: "构建")
            }));
        return requestId;
    }

    private static void Invoke(InteractionHub hub, string methodName, params object?[] arguments)
    {
        var method = typeof(InteractionHub).GetMethod(
                         methodName,
                         BindingFlags.Instance | BindingFlags.NonPublic)
                     ?? throw new InvalidOperationException($"InteractionHub.{methodName} was not found");
        method.Invoke(hub, arguments);
    }

    [Fact]
    public void ApprovalFromAnotherSession_IsNotSurfacedInTheOpenSession()
    {
        using var hub = new TestHub(HubWith(Session("A", "会话 A"), Session("B", "会话 B")));
        Approve(hub.Value, "B");

        Assert.Null(hub.Value.ApprovalFor("A"));
        Assert.Equal(1, hub.Value.PendingElsewhereCount("A"));
        Assert.NotNull(hub.Value.ApprovalFor("B"));

        var group = Assert.Single(hub.Value.PendingGroups);
        Assert.Equal("B", group.Session.DisplaySessionId);
        Assert.Equal("会话 B", group.Session.Title);
        Assert.Equal("待审批", hub.Value.PendingSummaryFor("B"));
    }

    [Fact]
    public void ApprovalForTheOpenSession_IsSurfacedWithoutACrossSessionCount()
    {
        using var hub = new TestHub(HubWith(Session("A", "会话 A"), Session("B", "会话 B")));
        var requestId = Approve(hub.Value, "A");

        var approval = hub.Value.ApprovalFor("A");
        Assert.NotNull(approval);
        Assert.Equal(requestId, approval!.RequestId);
        Assert.Equal("会话 A", approval.SessionTitle);
        Assert.Equal(0, hub.Value.PendingElsewhereCount("A"));
        Assert.Empty(hub.Value.DescribeElsewhere("A"));
    }

    [Fact]
    public void TwoSessionsKeepTheirOwnCards()
    {
        using var hub = new TestHub(HubWith(Session("A", "会话 A"), Session("B", "会话 B")));
        var approvalA = Approve(hub.Value, "A", "pwsh");
        var approvalB = Approve(hub.Value, "B", "write");

        Assert.Equal(approvalA, hub.Value.ApprovalFor("A")!.RequestId);
        Assert.Equal(approvalB, hub.Value.ApprovalFor("B")!.RequestId);
        Assert.NotEqual(hub.Value.ApprovalFor("A")!.RequestId, hub.Value.ApprovalFor("B")!.RequestId);
        Assert.Equal(2, hub.Value.PendingGroups.Count);
        Assert.Equal(1, hub.Value.PendingElsewhereCount("A"));
        Assert.Equal(1, hub.Value.PendingElsewhereCount("B"));
    }

    [Fact]
    public void SubagentRequest_IsAttributedToTheVisibleParent()
    {
        using var hub = new TestHub(HubWith(
            Session("parent", "父会话"),
            Session("child", "子代理", parentSessionId: "parent", origin: "subagent")));
        Approve(hub.Value, "child");

        var approval = hub.Value.ApprovalFor("parent");
        Assert.NotNull(approval);
        Assert.Equal("child", approval!.OwnerSessionId);
        Assert.Equal("parent", approval.Session.DisplaySessionId);
        Assert.True(approval.Session.IsSubagent);
        Assert.Equal("子代理会话", approval.SessionBadgeText);
        Assert.Equal("父会话", approval.SessionTitle);
        Assert.Null(hub.Value.ApprovalFor("child"));
    }

    [Fact]
    public void UnknownSession_FallsBackToAShortIdAndStaysAnswerable()
    {
        using var hub = new TestHub(HubWith(Session("A", "会话 A")));
        Approve(hub.Value, "session-unknown-123456");

        var approval = Assert.Single(hub.Value.Approvals);
        Assert.False(approval.Session.IsOpenable);
        Assert.Equal("未知会话", approval.SessionBadgeText);
        Assert.Contains("session-un", approval.SessionTitle);
        Assert.True(approval.CanRespond);
        Assert.Single(hub.Value.PendingGroups);
    }

    [Fact]
    public void CancelledRequest_DisappearsImmediately()
    {
        using var hub = new TestHub(HubWith(Session("A", "会话 A")));
        var requestId = Approve(hub.Value, "A");
        Assert.NotNull(hub.Value.ApprovalFor("A"));

        Invoke(hub.Value, "CancelOnUi", requestId);

        Assert.Null(hub.Value.ApprovalFor("A"));
        Assert.Empty(hub.Value.PendingGroups);
        Assert.Contains("已在桌面处理", hub.Value.Notice);
        Assert.Empty(hub.Value.Approvals);
    }

    [Fact]
    public void DismissForSession_OnlyClearsThatSession()
    {
        using var hub = new TestHub(HubWith(Session("A", "会话 A"), Session("B", "会话 B")));
        Approve(hub.Value, "A");
        Approve(hub.Value, "B");

        hub.Value.DismissForSession("A", "本轮结束");

        Assert.Null(hub.Value.ApprovalFor("A"));
        Assert.NotNull(hub.Value.ApprovalFor("B"));
        Assert.Single(hub.Value.PendingGroups);
    }

    [Fact]
    public void HostExpiresAt_IsUsedInsteadOfTheLocalTwoMinuteGuard()
    {
        using var hub = new TestHub(HubWith(Session("A", "会话 A")));
        var expiresAt = DateTimeOffset.Now.AddMinutes(45);
        Approve(hub.Value, "A", expiresAt: expiresAt);

        var approval = Assert.Single(hub.Value.Approvals);
        Assert.Equal(expiresAt, approval.ExpiresAt);

        Invoke(hub.Value, "OnTick");
        Assert.False(approval.IsExpired);
        Assert.NotNull(hub.Value.ApprovalFor("A"));
    }

    [Fact]
    public void ExpiredRequest_IsMarkedAndNoLongerAnswerable()
    {
        using var hub = new TestHub(HubWith(Session("A", "会话 A")));
        Approve(hub.Value, "A", expiresAt: DateTimeOffset.Now.AddSeconds(-1));

        Invoke(hub.Value, "OnTick");

        var approval = Assert.Single(hub.Value.Approvals);
        Assert.True(approval.IsExpired);
        Assert.Equal("已失效", approval.StatusText);
        Assert.Null(hub.Value.ApprovalFor("A"));
        Assert.Empty(hub.Value.PendingGroups);
    }

    [Fact]
    public void CatalogRefresh_RetitlesAnAlreadyVisibleRequest()
    {
        using var hub = new TestHub(HubWith(Session("A", "会话 A")));
        Approve(hub.Value, "late-session");

        Assert.Equal("未知会话", Assert.Single(hub.Value.Approvals).SessionBadgeText);

        hub.Value.UpdateSessionCatalog(
            new Dictionary<string, SessionSummary>(StringComparer.Ordinal)
            {
                ["late-session"] = Session("late-session", "迟到会话")
            },
            new Dictionary<string, string?>(StringComparer.Ordinal) { ["late-session"] = "工作区 X" });

        var approval = Assert.Single(hub.Value.Approvals);
        Assert.Equal("迟到会话", approval.SessionTitle);
        Assert.True(approval.Session.IsOpenable);
        Assert.Equal("工作区 X", approval.WorkspaceText);
    }

    [Fact]
    public void Notice_NamesTheOwningSession()
    {
        using var hub = new TestHub(HubWith(Session("A", "会话 A"), Session("B", "会话 B")));
        Approve(hub.Value, "B", "write");

        Assert.Contains("会话 B", hub.Value.Notice);
        Assert.Contains("write", hub.Value.Notice);
    }

    /// <summary>Keeps each test's hub explicit; the timer is never started here, so disposal is a no-op.</summary>
    private sealed class TestHub : IDisposable
    {
        public TestHub(InteractionHub value)
        {
            Value = value;
        }

        public InteractionHub Value { get; }

        public void Dispose()
        {
        }
    }
}
