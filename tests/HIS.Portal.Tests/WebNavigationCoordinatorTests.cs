using HIS.Portal.Modules.WebDemo;
using Xunit;

namespace HIS.Portal.Tests;

public sealed class WebNavigationCoordinatorTests
{
    private static readonly Uri Expected = new("file:///F:/demo/index.html");

    [Fact]
    public void SuccessCompletesTheCurrentAttemptOnly()
    {
        var gate = new WebNavigationCoordinator();
        Assert.True(gate.Begin(Expected));
        Assert.Equal(WebNavigationPhase.Loading, gate.Phase);

        Assert.Equal(
            WebNavigationCompletion.Ready,
            gate.Complete(gate.Attempt, isSuccess: true, request: Expected));
        Assert.Equal(WebNavigationPhase.Ready, gate.Phase);
        Assert.Equal(1, gate.CompletionCount);
    }

    [Fact]
    public void IsSuccessFalseIsFailureAndNeverReady()
    {
        var gate = new WebNavigationCoordinator();
        gate.Begin(Expected);

        Assert.Equal(
            WebNavigationCompletion.Failed,
            gate.Complete(gate.Attempt, isSuccess: false, request: Expected));
        Assert.Equal(WebNavigationPhase.Failed, gate.Phase);
        Assert.Contains("IsSuccess", gate.FailureDetail);

        // A late successful callback from the same failed attempt must not revive the form.
        Assert.Equal(
            WebNavigationCompletion.Ignored,
            gate.Complete(gate.Attempt, isSuccess: true, request: Expected));
        Assert.Equal(WebNavigationPhase.Failed, gate.Phase);
    }

    [Fact]
    public void AdapterReadyButNavigationTimeoutThenLateSuccessIsIgnored()
    {
        var gate = new WebNavigationCoordinator();
        gate.Begin(Expected);

        Assert.True(gate.Timeout(gate.Attempt));
        Assert.Equal(WebNavigationPhase.TimedOut, gate.Phase);

        Assert.Equal(
            WebNavigationCompletion.Ignored,
            gate.Complete(gate.Attempt, isSuccess: true, request: Expected));
        Assert.Equal(WebNavigationPhase.TimedOut, gate.Phase);
    }

    [Fact]
    public void RetryCreatesANewAttemptAndRejectsTheOldCompletion()
    {
        var gate = new WebNavigationCoordinator();
        gate.Begin(Expected);
        var oldAttempt = gate.Attempt;
        Assert.True(gate.Timeout(oldAttempt));

        Assert.True(gate.Begin(Expected));
        var newAttempt = gate.Attempt;
        Assert.NotEqual(oldAttempt, newAttempt);

        Assert.Equal(
            WebNavigationCompletion.Ignored,
            gate.Complete(oldAttempt, isSuccess: true, request: Expected));
        Assert.Equal(WebNavigationPhase.Loading, gate.Phase);

        Assert.Equal(
            WebNavigationCompletion.Ready,
            gate.Complete(newAttempt, isSuccess: true, request: Expected));
        Assert.Equal(WebNavigationPhase.Ready, gate.Phase);
    }

    [Fact]
    public void UnexpectedRequestDoesNotMarkReadyAndTheCorrectRequestCanStillComplete()
    {
        var gate = new WebNavigationCoordinator();
        gate.Begin(Expected);

        Assert.Equal(
            WebNavigationCompletion.Ignored,
            gate.Complete(gate.Attempt, isSuccess: true, request: new Uri("file:///F:/demo/other.html")));
        Assert.Equal(WebNavigationPhase.Loading, gate.Phase);

        Assert.Equal(
            WebNavigationCompletion.Ready,
            gate.Complete(gate.Attempt, isSuccess: true, request: Expected));
    }


    [Fact]
    public void EmptyRequestIsIgnoredForSuccessAndFailure()
    {
        var gate = new WebNavigationCoordinator();
        gate.Begin(Expected);

        Assert.Equal(
            WebNavigationCompletion.Ignored,
            gate.Complete(gate.Attempt, isSuccess: true, request: null));
        Assert.Equal(
            WebNavigationCompletion.Ignored,
            gate.Complete(gate.Attempt, isSuccess: false, request: null));
        Assert.Equal(WebNavigationPhase.Loading, gate.Phase);
    }

    [Fact]
    public void ForeignFailureIsRejectedBeforeItCanEnterFailedState()
    {
        var gate = new WebNavigationCoordinator();
        gate.Begin(Expected);

        Assert.Equal(
            WebNavigationCompletion.Ignored,
            gate.Complete(gate.Attempt, isSuccess: false, request: new Uri("https://example.invalid/F:/demo/index.html")));
        Assert.Equal(WebNavigationPhase.Loading, gate.Phase);

        Assert.Equal(
            WebNavigationCompletion.Failed,
            gate.Complete(gate.Attempt, isSuccess: false, request: Expected));
        Assert.Equal(WebNavigationPhase.Failed, gate.Phase);
    }

    [Fact]
    public void RemoteUriIsNotAcceptedByFileLocalPathFallback()
    {
        var gate = new WebNavigationCoordinator();
        gate.Begin(Expected);

        Assert.Equal(
            WebNavigationCompletion.Ignored,
            gate.Complete(gate.Attempt, isSuccess: true, request: new Uri("https://example.invalid/F:/demo/index.html")));
        Assert.Equal(WebNavigationPhase.Loading, gate.Phase);
    }

    [Fact]
    public void DisposedCoordinatorIgnoresEveryLateSignal()
    {
        var gate = new WebNavigationCoordinator();
        gate.Begin(Expected);
        gate.Dispose();

        Assert.False(gate.Begin(Expected));
        Assert.False(gate.Timeout(gate.Attempt));
        Assert.Equal(
            WebNavigationCompletion.Ignored,
            gate.Complete(gate.Attempt, isSuccess: true, request: Expected));
        Assert.Equal(WebNavigationPhase.Disposed, gate.Phase);
    }
}
