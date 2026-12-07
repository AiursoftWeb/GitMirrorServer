using System.Net;
using System.Net.Sockets;
using Aiursoft.GitMirrorServer.Entities;

namespace Aiursoft.GitMirrorServer.Services;

public static class RepositoryMirrorRetryRunner
{
    public const int MaximumAttempts = 4;

    public static TimeSpan GetRetryDelay(int attempt) => TimeSpan.FromSeconds(5 * Math.Pow(2, attempt - 1));

    public static bool IsTransientException(Exception ex) => ex switch
    {
        OperationCanceledException => false,
        HttpRequestException httpEx => httpEx.StatusCode is null
            or HttpStatusCode.RequestTimeout
            or HttpStatusCode.TooManyRequests
            or >= HttpStatusCode.InternalServerError,
        IOException => true,
        SocketException => true,
        _ => ex.InnerException is not null && IsTransientException(ex.InnerException)
    };

    public static async Task<T> ExecuteTransientAsync<T>(
        Func<Task<T>> action,
        Action<int, TimeSpan, Exception> logWarning,
        Func<TimeSpan, Task>? delayAsync = null)
    {
        delayAsync ??= Task.Delay;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await action();
            }
            catch (Exception ex) when (attempt < MaximumAttempts && IsTransientException(ex))
            {
                var retryDelay = GetRetryDelay(attempt);
                logWarning(attempt, retryDelay, ex);
                await delayAsync(retryDelay);
            }
        }
    }

    public static async Task RunAsync(
        string repositoryName,
        MirrorJobExecution jobExecution,
        MirrorRepoExecution repoExecution,
        Func<Task> mirrorRepositoryAsync,
        Action cleanupRepository,
        Action<string> log,
        Action<int, Exception> logError,
        Func<TimeSpan, Task>? delayAsync = null,
        Action<int, Exception>? logWarning = null)
    {
        delayAsync ??= Task.Delay;
        Exception? lastException = null;

        for (var attempt = 1; attempt <= MaximumAttempts; attempt++)
        {
            log($"Attempt {attempt}/{MaximumAttempts} for repository {repositoryName}");

            try
            {
                await mirrorRepositoryAsync();
                repoExecution.IsSuccess = true;
                jobExecution.SuccessCount++;
                return;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                lastException = ex;
                var isFinalAttempt = attempt >= MaximumAttempts;
                log($"Attempt {attempt}/{MaximumAttempts} failed for repository {repositoryName}: {ex}");
                if (isFinalAttempt)
                {
                    logError(attempt, ex);
                }
                else
                {
                    logWarning?.Invoke(attempt, ex);
                }

                try
                {
                    cleanupRepository();
                }
                catch (Exception cleanupException)
                {
                    log($"Failed to clean local repository {repositoryName} after attempt " +
                        $"{attempt}/{MaximumAttempts}: {cleanupException}");
                    if (isFinalAttempt)
                    {
                        logError(attempt, cleanupException);
                    }
                    else
                    {
                        logWarning?.Invoke(attempt, cleanupException);
                    }
                }

                if (!isFinalAttempt)
                {
                    var retryDelay = GetRetryDelay(attempt);
                    log($"Retrying repository {repositoryName} in {retryDelay.TotalSeconds:0} seconds");
                    await delayAsync(retryDelay);
                }
            }
        }

        var finalError = $"Failed to mirror repository {repositoryName} after {MaximumAttempts} attempts. " +
            $"Last error: {lastException!.Message}";
        log(finalError);
        repoExecution.ErrorMessage = finalError;
        repoExecution.IsSuccess = false;
        jobExecution.FailureCount++;
        jobExecution.IsSuccess = false;
    }
}
