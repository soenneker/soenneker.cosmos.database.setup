using System;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Soenneker.Utils.Retry;
using Soenneker.Cosmos.Client.Abstract;
using Soenneker.Cosmos.Database.Setup.Abstract;
using Soenneker.Extensions.Configuration;
using Soenneker.Extensions.String;
using Soenneker.Extensions.Task;
using Soenneker.Extensions.ValueTask;
using Soenneker.Utils.Random;

namespace Soenneker.Cosmos.Database.Setup;

/// <inheritdoc cref="ICosmosDatabaseSetupUtil" />
public sealed class CosmosDatabaseSetupUtil : ICosmosDatabaseSetupUtil
{
    private static readonly Action<ILogger, string?, double, int, Exception?> _logRetryDatabase =
        LoggerMessage.Define<string?, double, int>(LogLevel.Warning, default,
            "*** CosmosDatabaseSetupUtil *** Failed to ensure database ({databaseName}), trying again in {delay}s ... count: {retryCount}");

    private static readonly Action<ILogger, string, Exception?> _logEnsuringDatabase =
        LoggerMessage.Define<string>(LogLevel.Debug, default,
            "Ensuring Cosmos database ({databaseName}) exists ... if not, creating");

    private static readonly Action<ILogger, string, Exception?> _logEnsuredDatabase =
        LoggerMessage.Define<string>(LogLevel.Debug, default,
            "Ensured Cosmos database ({databaseName})");

    private static readonly Action<ILogger, int, string, Exception?> _logThroughput =
        LoggerMessage.Define<int, string>(LogLevel.Debug, default, "Using Cosmos DB throughput ({throughput} RU - {throughputType})...",
            new LogDefineOptions { SkipEnabledCheck = true });

    private readonly ILogger<CosmosDatabaseSetupUtil> _logger;
    private readonly IConfiguration _config;
    private readonly ICosmosClientUtil _clientUtil;
    private readonly RetryPolicy _retryPolicy;

    public CosmosDatabaseSetupUtil(IConfiguration config, ILogger<CosmosDatabaseSetupUtil> logger, ICosmosClientUtil clientUtil)
    {
        _config = config;
        _logger = logger;
        _clientUtil = clientUtil;

        _retryPolicy = new RetryPolicy(5, Backoff.Custom(static attempt => TimeSpan.FromSeconds(Math.Pow(2, attempt))
            + TimeSpan.FromMilliseconds(RandomUtil.Next(0, 1000))))
        {
            ShouldRetry = static ex => ex is HttpRequestException or TimeoutException ||
                ex is CosmosException cosmos && (cosmos.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests or
                    HttpStatusCode.InternalServerError or HttpStatusCode.ServiceUnavailable || (int) cosmos.StatusCode == 449),
            OnRetry = retry =>
            {
                _logRetryDatabase(_logger, retry.Context.OperationKey, retry.Delay.TotalSeconds, retry.AttemptNumber + 1, retry.Exception);
                return default;
            }
        };
    }

    public ValueTask<Microsoft.Azure.Cosmos.Database> Ensure(CancellationToken cancellationToken = default)
    {
        var databaseName = _config.GetStringStrict("Azure:Cosmos:DatabaseName");
        var endpoint = _config.GetStringStrict("Azure:Cosmos:Endpoint");
        var accountKey = _config.GetStringStrict("Azure:Cosmos:AccountKey");

        return Ensure(endpoint, accountKey, databaseName, cancellationToken);
    }

    public async ValueTask<Microsoft.Azure.Cosmos.Database> Ensure(string endpoint, string accountKey, string databaseName, CancellationToken cancellationToken = default)
    {
        if (_logger.IsEnabled(LogLevel.Debug))
            _logEnsuringDatabase(_logger, databaseName, null);

        CosmosClient client = await _clientUtil.Get(endpoint, accountKey, cancellationToken).NoSync();
        ThroughputProperties databaseThroughput = GetDatabaseThroughput();

        DatabaseResponse? databaseResponse = await _retryPolicy.RunAsync(async token =>
            await client.CreateDatabaseIfNotExistsAsync(databaseName, databaseThroughput, cancellationToken: token).NoSync(),
            cancellationToken, operationKey: databaseName).NoSync();

        if (_logger.IsEnabled(LogLevel.Debug))
            _logEnsuredDatabase(_logger, databaseName, null);

        DatabaseResponse ensuredResponse = databaseResponse ??
                                            throw new InvalidOperationException($"Cosmos did not return a response while ensuring database '{databaseName}'.");
        Microsoft.Azure.Cosmos.Database database = ensuredResponse.Database;

        await SetDatabaseThroughput(database, databaseThroughput, cancellationToken).NoSync();

        return database;
    }

    private async ValueTask SetDatabaseThroughput(Microsoft.Azure.Cosmos.Database database, ThroughputProperties databaseThroughput,
        CancellationToken cancellationToken)
    {
        var replaceDatabaseThroughput = _config.GetValue<bool>("Azure:Cosmos:ReplaceDatabaseThroughput");

        if (replaceDatabaseThroughput)
        {
            _logger.LogInformation("Setting database throughput...");

            await database.ReplaceThroughputAsync(databaseThroughput, cancellationToken: cancellationToken).NoSync();

            _logger.LogDebug("Finished setting database throughput");
        }
    }

    private static int ParseThroughput(string value)
    {
        // Keep the converter fallback for hexadecimal values and its existing exception behavior.
        if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int throughput))
            return throughput;

        return (int)new System.ComponentModel.Int32Converter().ConvertFromInvariantString(value)!;
    }

    private ThroughputProperties GetDatabaseThroughput()
    {
        int throughput = ParseThroughput(_config.GetStringStrict("Azure:Cosmos:DatabaseThroughput"));
        var throughputType = _config.GetStringStrict("Azure:Cosmos:DatabaseThroughputType");

        ThroughputProperties properties = throughputType.EqualsIgnoreCase("autoscale")
            ? ThroughputProperties.CreateAutoscaleThroughput(throughput)
            : ThroughputProperties.CreateManualThroughput(throughput);

        if (_logger.IsEnabled(LogLevel.Debug))
            _logThroughput(_logger, throughput, throughputType, null);
        return properties;
    }

}
