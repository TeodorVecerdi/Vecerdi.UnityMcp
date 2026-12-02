using UnityEditor.TestTools.TestRunner.Api;

namespace Vecerdi.UnityMcp.Commands;

/// <summary>
/// Reports every test run in the editor to <see cref="McpTestRunStore"/>, whatever started it (#606). A plain class
/// registered once per code load (<see cref="McpTestRunStore.Initialize"/>): the Test Framework drops its callbacks on
/// a domain reload but resumes the run, so this one picks the run up again after the reload (#556).
/// </summary>
internal sealed class McpTestRunObserver : IErrorCallbacks {
    public void RunStarted(ITestAdaptor testsToRun) => McpTestRunStore.OnRunStarted(testsToRun);

    public void RunFinished(ITestResultAdaptor result) => McpTestRunStore.OnRunFinished(result);

    public void TestStarted(ITestAdaptor test) {
        if (!test.IsSuite) McpTestRunStore.OnTestStarted(test);
    }

    public void TestFinished(ITestResultAdaptor result) {
        if (!result.Test.IsSuite) McpTestRunStore.OnTestFinished(result);
    }

    public void OnError(string message) => McpTestRunStore.OnRunError(message);
}
