using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Orchestrator.Services.Locality;

/// <summary>
/// Which country an internet address is in, from DB-IP's free list (CC BY 4.0: pages that show
/// a result link to db-ip.com). The whole list is kept here, so no node's address is sent to
/// anyone. A new one is out every month. The last one is kept in the database, so a restart
/// needs no download, and it stays in use when a download fails.
/// </summary>
public class IpCountryList : BackgroundService
{
    private const string DefaultUrl = "https://download.db-ip.com/free/dbip-country-lite-{0:yyyy-MM}.csv.gz";

    private readonly record struct Range(UInt128 First, UInt128 Last, string Country);

    private readonly IMongoCollection<BsonDocument>? _stored;
    private readonly IHttpClientFactory _http;
    private readonly string _url;
    private readonly ILogger<IpCountryList> _logger;
    private volatile Range[]? _ranges;
    private string? _month;

    public IpCountryList(
        IHttpClientFactory http, IConfiguration configuration, ILogger<IpCountryList> logger, IMongoDatabase? database = null)
    {
        _http = http;
        _url = configuration["LocationCheck:ListUrl"] ?? DefaultUrl;
        _logger = logger;
        _stored = database?.GetCollection<BsonDocument>("ipCountryList");
    }

    /// <summary>False until the first list ever is here. Until then no node's country can be confirmed.</summary>
    public bool IsReady => _ranges != null;

    /// <summary>ISO 3166-1 alpha-2 code, or null for an address that is in no country, such as a private one.</summary>
    public string? CountryOf(IPAddress? address)
    {
        if (address == null || _ranges is not { } ranges) return null;
        var wanted = Number(address);
        int low = 0, high = ranges.Length - 1;
        while (low <= high)
        {
            var middle = (low + high) / 2;
            if (wanted < ranges[middle].First) high = middle - 1;
            else if (wanted > ranges[middle].Last) low = middle + 1;
            else return ranges[middle].Country;
        }
        return null;
    }

    /// <summary>The stored list is in use before the first node calls.</summary>
    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        if (_stored != null)
        {
            try
            {
                var stored = await _stored.Find(FilterDefinition<BsonDocument>.Empty).FirstOrDefaultAsync(cancellationToken);
                if (stored != null) Use(stored["file"].AsByteArray, stored["month"].AsString);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "The stored list of countries by internet address can't be read");
            }
        }
        await base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var month = $"{DateTime.UtcNow:yyyy-MM}";
            if (_month != month)
            {
                try
                {
                    var file = await FetchAsync(stoppingToken);
                    Use(file, month);
                    if (_stored != null)
                        await _stored.ReplaceOneAsync(new BsonDocument("_id", "current"),
                            new BsonDocument { ["_id"] = "current", ["month"] = month, ["file"] = file },
                            new ReplaceOptions { IsUpsert = true }, stoppingToken);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    _logger.LogWarning(
                        "No new list of countries by internet address ({Error}); in use: {Month}", ex.Message, _month ?? "none");
                }
            }
            await Task.Delay(_month == month ? TimeSpan.FromHours(6) : TimeSpan.FromMinutes(30), stoppingToken);
        }
    }

    private async Task<byte[]> FetchAsync(CancellationToken ct)
    {
        var url = new Uri(string.Format(CultureInfo.InvariantCulture, _url, DateTime.UtcNow));
        if (url.IsFile) return await File.ReadAllBytesAsync(url.LocalPath, ct); // the local test stack's own list
        using var http = _http.CreateClient();
        http.MaxResponseContentBufferSize = 15 << 20; // about 5 MB today; the database takes 16 MB
        return await http.GetByteArrayAsync(url, ct);
    }

    private void Use(byte[] file, string month)
    {
        _ranges = Read(file);
        _month = month;
        _logger.LogInformation("Countries by internet address: list of {Month}, {Count} ranges", month, _ranges.Length);
    }

    /// <summary>Lines of "first address,last address,country", usually packed with gzip.</summary>
    private static Range[] Read(byte[] file)
    {
        Stream content = new MemoryStream(file);
        if (file is [0x1f, 0x8b, ..]) content = new GZipStream(content, CompressionMode.Decompress);
        using var lines = new StreamReader(content);
        var ranges = new List<Range>();
        while (lines.ReadLine() is { } line)
        {
            var parts = line.Split(',');
            if (parts.Length == 3 &&
                IPAddress.TryParse(parts[0].Trim('"'), out var first) && IPAddress.TryParse(parts[1].Trim('"'), out var last))
                ranges.Add(new Range(Number(first), Number(last), string.Intern(parts[2].Trim('"').ToUpperInvariant())));
        }
        if (ranges.Count == 0) throw new InvalidDataException("the file has no address ranges");
        ranges.Sort((a, b) => a.First.CompareTo(b.First));
        return ranges.ToArray();
    }

    private static UInt128 Number(IPAddress address) =>
        BinaryPrimitives.ReadUInt128BigEndian(address.MapToIPv6().GetAddressBytes());
}
