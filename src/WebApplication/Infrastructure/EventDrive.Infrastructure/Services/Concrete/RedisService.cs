namespace EventDrive.Infrastructure.Services.Concrete;

using Abstract;
using DTOs;
using StackExchange.Redis;
using System.Linq;

internal class RedisService : IEventStreamService
{
    private const string StreamKey = "itemsLog";

    private readonly IConnectionMultiplexer _connectionMultiplexer;

    public RedisService(IConnectionMultiplexer connectionMultiplexer)
    {
        _connectionMultiplexer = connectionMultiplexer;
    }

    public async Task WriteToStreamAsync(IEnumerable<MyDto> items, CancellationToken cancellationToken)
    {
        var database = _connectionMultiplexer.GetDatabase();

        // XADD adds a single entry, so all of them are sent together in one MULTI/EXEC: one round trip for the whole
        // list, and Redis runs them in list order with no entries from other clients in between.
        var transaction = database.CreateTransaction();

        // These only complete after EXEC, so they must not be awaited before ExecuteAsync is called.
        var writes = items.Select(item => StreamDataAsync(transaction, item)).ToArray();
        var execution = transaction.ExecuteAsync();

        // The writes are awaited too, because an XADD that fails inside EXEC is only reported on its own task.
        await Task.WhenAll([execution, .. writes]);
    }

    private static Task<RedisValue> StreamDataAsync(IDatabaseAsync redisDb, MyDto item)
    {
        var nameValuePair = new NameValueEntry[]
        {
            new("id", item.Id),
            new("name", item.Name)
        };

        return redisDb.StreamAddAsync(StreamKey, nameValuePair);
    }
}