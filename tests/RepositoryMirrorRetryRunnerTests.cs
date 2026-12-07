using System.Net;
using System.Net.Sockets;
using Aiursoft.GitMirrorServer.Entities;
using Aiursoft.GitMirrorServer.Services;

namespace Aiursoft.GitMirrorServer.Tests;

[TestClass]
public class RepositoryMirrorRetryRunnerTests
{
    [TestMethod]
    public async Task RunAsync_FirstAttemptSucceeds_RecordsOneSuccessWithoutRetry()
    {
        var state = CreateState();
        var attempts = 0;
        var cleanupCount = 0;
        var delays = new List<TimeSpan>();
        var logs = new List<string>();
        var warnings = new List<(int Attempt, Exception Exception)>();
        var errors = new List<(int Attempt, Exception Exception)>();

        await RepositoryMirrorRetryRunner.RunAsync(
            "example",
            state.Job,
            state.Repository,
            () =>
            {
                attempts++;
                return Task.CompletedTask;
            },
            () => cleanupCount++,
            logs.Add,
            (attempt, ex) => errors.Add((attempt, ex)),
            delay =>
            {
                delays.Add(delay);
                return Task.CompletedTask;
            },
            (attempt, ex) => warnings.Add((attempt, ex)));

        Assert.AreEqual(1, attempts);
        Assert.AreEqual(0, cleanupCount);
        Assert.AreEqual(0, delays.Count);
        Assert.AreEqual(0, warnings.Count);
        Assert.AreEqual(0, errors.Count);
        Assert.AreEqual(1, state.Job.SuccessCount);
        Assert.AreEqual(0, state.Job.FailureCount);
        Assert.IsTrue(state.Job.IsSuccess);
        Assert.IsTrue(state.Repository.IsSuccess);
        Assert.IsNull(state.Repository.ErrorMessage);
        Assert.IsTrue(logs.Any(log => log.Contains("Attempt 1/4", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task RunAsync_TransientFailures_LogsWarningsOnlyAndStopsAfterSuccessfulAttempt()
    {
        var state = CreateState();
        var attempts = 0;
        var cleanupCount = 0;
        var delays = new List<TimeSpan>();
        var logs = new List<string>();
        var warnings = new List<(int Attempt, Exception Exception)>();
        var errors = new List<(int Attempt, Exception Exception)>();

        await RepositoryMirrorRetryRunner.RunAsync(
            "example",
            state.Job,
            state.Repository,
            () =>
            {
                attempts++;
                return attempts < 3
                    ? Task.FromException(new InvalidOperationException($"failure {attempts}"))
                    : Task.CompletedTask;
            },
            () => cleanupCount++,
            logs.Add,
            (attempt, ex) => errors.Add((attempt, ex)),
            delay =>
            {
                delays.Add(delay);
                return Task.CompletedTask;
            },
            (attempt, ex) => warnings.Add((attempt, ex)));

        Assert.AreEqual(3, attempts);
        Assert.AreEqual(2, cleanupCount);
        Assert.AreEqual(2, warnings.Count);
        Assert.AreEqual(0, errors.Count);
        CollectionAssert.AreEqual(
            new[] { TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10) },
            delays);
        Assert.AreEqual(1, state.Job.SuccessCount);
        Assert.AreEqual(0, state.Job.FailureCount);
        Assert.IsTrue(state.Job.IsSuccess);
        Assert.IsTrue(state.Repository.IsSuccess);
        Assert.IsTrue(logs.Any(log => log.Contains("Attempt 2/4 failed", StringComparison.Ordinal)));
        Assert.IsTrue(logs.Any(log => log.Contains("Attempt 3/4", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task RunAsync_AllAttemptsFail_LogsThreeWarningsAndOneFinalError()
    {
        var state = CreateState();
        var attempts = 0;
        var cleanupCount = 0;
        var loggedWarnings = new List<(int Attempt, Exception Exception)>();
        var loggedExceptions = new List<(int Attempt, Exception Exception)>();
        var delays = new List<TimeSpan>();
        var logs = new List<string>();

        await RepositoryMirrorRetryRunner.RunAsync(
            "example",
            state.Job,
            state.Repository,
            () =>
            {
                attempts++;
                return Task.FromException(new InvalidOperationException($"failure {attempts}"));
            },
            () => cleanupCount++,
            logs.Add,
            (attempt, exception) => loggedExceptions.Add((attempt, exception)),
            delay =>
            {
                delays.Add(delay);
                return Task.CompletedTask;
            },
            (attempt, exception) => loggedWarnings.Add((attempt, exception)));

        Assert.AreEqual(4, attempts);
        Assert.AreEqual(4, cleanupCount);
        Assert.AreEqual(3, loggedWarnings.Count);
        Assert.AreEqual(1, loggedExceptions.Count);
        Assert.AreEqual(4, loggedExceptions.Single().Attempt);
        CollectionAssert.AreEqual(
            new[] { TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(20) },
            delays);
        Assert.AreEqual(0, state.Job.SuccessCount);
        Assert.AreEqual(1, state.Job.FailureCount);
        Assert.IsFalse(state.Job.IsSuccess);
        Assert.IsFalse(state.Repository.IsSuccess);
        StringAssert.Contains(state.Repository.ErrorMessage, "after 4 attempts");
        StringAssert.Contains(state.Repository.ErrorMessage, "failure 4");

        for (var attempt = 1; attempt <= RepositoryMirrorRetryRunner.MaximumAttempts; attempt++)
        {
            Assert.IsTrue(logs.Any(log => log.Contains($"Attempt {attempt}/4", StringComparison.Ordinal)));
        }
    }

    [TestMethod]
    public async Task RunAsync_LongFailure_RemainsPersistableAndAllowsNextRepository()
    {
        var state = CreateState();
        var logs = new List<string>();
        await RepositoryMirrorRetryRunner.RunAsync(
            "blocked", state.Job, state.Repository,
            () => Task.FromException(new InvalidOperationException(new string('x', 120000))),
            () => { }, logs.Add, (_, _) => { }, _ => Task.CompletedTask);
        state.Repository.Log = string.Join(Environment.NewLine, logs);
        state.Job.ErrorMessage = new string('x', 10000);

        Assert.AreEqual(5000, state.Repository.ErrorMessage!.Length);
        Assert.AreEqual(100000, state.Repository.Log.Length);
        Assert.AreEqual(2000, state.Job.ErrorMessage.Length);

        var next = CreateState().Repository;
        await RepositoryMirrorRetryRunner.RunAsync(
            "next", state.Job, next, () => Task.CompletedTask,
            () => { }, _ => { }, (_, _) => { });
        Assert.IsTrue(next.IsSuccess);
        Assert.AreEqual(1, state.Job.SuccessCount);
        Assert.AreEqual(1, state.Job.FailureCount);
        Assert.IsFalse(state.Job.IsSuccess);
    }

    [TestMethod]
    public void ExecutionHistory_TruncationPreservesUnicodeAndShortMessages()
    {
        var state = CreateState();
        state.Repository.ErrorMessage = new string('x', 4999) + "😀";
        state.Repository.Log = new string('x', 99999) + "😀";
        state.Job.ErrorMessage = new string('x', 1999) + "😀";
        Assert.AreEqual(4999, state.Repository.ErrorMessage.Length);
        Assert.AreEqual(99999, state.Repository.Log.Length);
        Assert.AreEqual(1999, state.Job.ErrorMessage.Length);
        state.Repository.ErrorMessage = "failure";
        state.Repository.Log = null;
        state.Job.ErrorMessage = null;
        Assert.AreEqual("failure", state.Repository.ErrorMessage);
        Assert.IsNull(state.Repository.Log);
        Assert.IsNull(state.Job.ErrorMessage);
    }

    [TestMethod]
    public async Task CancellingAMirrorDuringRetryPreservesCompletedJobCounts()
    {
        var state = CreateState();
        state.Job.SuccessCount = 2;
        var attempts = 0;
        var cleanups = 0;
        var delays = new List<TimeSpan>();
        var warnings = new List<Exception>();
        var errors = new List<Exception>();
        var transient = new IOException("Remote unavailable");

        await Assert.ThrowsAsync<OperationCanceledException>(() => RepositoryMirrorRetryRunner.RunAsync(
            "example", state.Job, state.Repository,
            () => ++attempts == 1 ? Task.FromException(transient) : Task.FromCanceled(new CancellationToken(true)),
            () => cleanups++,
            _ => { },
            (_, error) => errors.Add(error),
            delay =>
            {
                delays.Add(delay);
                return Task.CompletedTask;
            },
            (_, warning) => warnings.Add(warning)));

        Assert.AreEqual(2, attempts);
        Assert.AreEqual(1, cleanups);
        CollectionAssert.AreEqual(new[] { TimeSpan.FromSeconds(5) }, delays);
        CollectionAssert.AreEqual(new Exception[] { transient }, warnings);
        Assert.AreEqual(0, errors.Count);
        Assert.AreEqual(2, state.Job.SuccessCount);
        Assert.AreEqual(0, state.Job.FailureCount);
        Assert.IsTrue(state.Job.IsSuccess);
        Assert.IsNull(state.Repository.ErrorMessage);
    }

    [TestMethod]
    public async Task RetryRecoversWhenCleanupOfFailedAttemptAlsoFails()
    {
        var state = CreateState();
        var attempts = 0;
        var syncError = new IOException("Remote temporarily unavailable");
        var cleanupError = new IOException("Workspace still in use");
        var warnings = new List<(int Attempt, Exception Error)>();
        var errors = new List<(int Attempt, Exception Error)>();

        await RepositoryMirrorRetryRunner.RunAsync("example", state.Job, state.Repository,
            () => ++attempts == 1 ? Task.FromException(syncError) : Task.CompletedTask,
            () => throw cleanupError,
            _ => { },
            (attempt, error) => errors.Add((attempt, error)),
            _ => Task.CompletedTask,
            (attempt, warning) => warnings.Add((attempt, warning)));

        Assert.AreEqual(2, attempts);
        CollectionAssert.AreEqual(new (int, Exception)[] { (1, syncError), (1, cleanupError) }, warnings);
        Assert.AreEqual(0, errors.Count);
        Assert.AreEqual(1, state.Job.SuccessCount);
        Assert.AreEqual(0, state.Job.FailureCount);
        Assert.IsTrue(state.Repository.IsSuccess);
        Assert.IsNull(state.Repository.ErrorMessage);
    }

    [TestMethod]
    public async Task ExecuteTransientAsync_RetriesConnectionRefusedUntilSuccess()
    {
        var attempts = 0;
        var delays = new List<TimeSpan>();
        var warnings = new List<int>();

        var result = await RepositoryMirrorRetryRunner.ExecuteTransientAsync(
            () =>
            {
                attempts++;
                if (attempts < 3)
                {
                    throw new HttpRequestException(
                        "Connection refused (gitlab.aiursoft.com:443)",
                        new SocketException((int)SocketError.ConnectionRefused));
                }

                return Task.FromResult("ok");
            },
            (attempt, _, _) => warnings.Add(attempt),
            delay =>
            {
                delays.Add(delay);
                return Task.CompletedTask;
            });

        Assert.AreEqual("ok", result);
        Assert.AreEqual(3, attempts);
        CollectionAssert.AreEqual(new[] { 1, 2 }, warnings);
        CollectionAssert.AreEqual(
            new[] { TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10) },
            delays);
    }

    [TestMethod]
    public async Task ExecuteTransientAsync_DoesNotRetryNonTransientHttpClientErrors()
    {
        var attempts = 0;
        var delays = new List<TimeSpan>();

        await Assert.ThrowsAsync<HttpRequestException>(() => RepositoryMirrorRetryRunner.ExecuteTransientAsync<string>(
            () =>
            {
                attempts++;
                throw new HttpRequestException("Unauthorized", null, HttpStatusCode.Unauthorized);
            },
            (_, _, _) => Assert.Fail("Non-transient 401 should not trigger retry warnings."),
            delay =>
            {
                delays.Add(delay);
                return Task.CompletedTask;
            }));

        Assert.AreEqual(1, attempts);
        Assert.AreEqual(0, delays.Count);
    }

    private static (MirrorJobExecution Job, MirrorRepoExecution Repository) CreateState()
    {
        var job = new MirrorJobExecution
        {
            Id = Guid.NewGuid(),
            IsSuccess = true
        };
        var repository = new MirrorRepoExecution
        {
            Id = Guid.NewGuid(),
            JobExecutionId = job.Id,
            FromOrg = "source",
            RepoName = "example",
            TargetOrg = "target"
        };

        return (job, repository);
    }
}
