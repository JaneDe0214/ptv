using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace YT8KBox.Core.Services;

public sealed class ReverseGeocoderEndpoints
{
    public string NominatimReverseBaseUrl { get; init; } = "https://nominatim.openstreetmap.org/reverse";
    public string BigDataCloudReverseBaseUrl { get; init; } = "https://api.bigdatacloud.net/data/reverse-geocode-client";
    public int NominatimMinIntervalMs { get; init; } = 1100;
    public int HttpTimeoutSeconds { get; init; } = 10;
    public bool EnableNetwork { get; init; } = true;
}

/// <summary>
/// 專為台灣影音典藏設計的 GPS 座標反向地理編碼服務（免 API Key、自動轉標準台灣郵政地址格式並支援全球地點繁中化）：
/// 1. 內建雙層記憶體＋本機磁碟永久快取 (data/geocode_cache.json，以約 11 公尺格點去重)，同一景點或家中數百張照片僅查 1 次網路。
/// 2. 主引擎採 OpenStreetMap Nominatim (zoom=18，含完整縣市／鄉鎮市區／村里／路街段巷弄／門牌號／地標) 並嚴格遵守禮貌速率限制與併發去重。
/// 3. 備援引擎採 BigDataCloud 免金鑰介面；若處於離線環境連續 3 次失敗即啟動斷路器，瞬間跳過網路等待不卡頓。
/// 4. 透過 Windows 原生 LCMapStringEx(zh-TW) 強制將可能混入的簡體地名轉為正統繁體中文（台灣），並依台灣地址「由大到小」習慣組合。
/// </summary>
public sealed class TaiwanReverseGeocoderService : IDisposable
{
    private const int CacheSchemaVersion = 1;
    private const uint LcMapTraditionalChinese = 0x04000000;

    private static readonly JsonSerializerOptions CacheJsonOptions = new()
    {
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static readonly HashSet<string> MundanePoiTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "toilets", "waste_basket", "waste_disposal", "recycling", "bench", "vending_machine",
        "parking_entrance", "parking_space", "bicycle_parking", "atm", "post_box", "telephone",
        "drinking_water", "shelter", "yes", "house", "residential", "apartments", "unclassified",
        "service", "footway", "path", "steps", "crossing", "traffic_signals", "bus_stop"
    };

    private static readonly HashSet<string> TaiwanOfficialCities = new(StringComparer.Ordinal)
    {
        "臺北市", "台北市", "新北市", "桃園市", "臺中市", "台中市", "臺南市", "台南市", "高雄市",
        "基隆市", "新竹市", "嘉義市"
    };

    private static readonly HashSet<string> EastAsiaBigToSmallCountries = new(StringComparer.OrdinalIgnoreCase)
    {
        "tw", "jp", "kr", "cn", "hk", "mo"
    };

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int LCMapStringEx(
        string lpLocaleName,
        uint dwMapFlags,
        string lpSrcStr,
        int cchSrc,
        [Out] char[]? lpDestStr,
        int cchDest,
        IntPtr lpVersionInformation,
        IntPtr lpReserved,
        IntPtr sortHandle);

    private sealed class GeocodeCacheDiskModel
    {
        public int Version { get; set; } = CacheSchemaVersion;
        public Dictionary<string, string> Entries { get; set; } = new(StringComparer.Ordinal);
    }

    public static TaiwanReverseGeocoderService Default { get; } = new();

    private readonly ReverseGeocoderEndpoints _endpoints;
    private readonly string _cacheFilePath;
    private readonly HttpClient _http;
    private readonly ConcurrentDictionary<string, string> _memoryCache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Task<string?>> _inFlightQueries = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _nominatimRateGate = new(1, 1);
    private readonly object _cacheSaveLock = new();

    private long _lastNominatimRequestTick;
    private int _consecutiveNetworkFailures;
    private long _offlineCooldownUntilTick;
    private int _cacheDirty;
    private int _disposed;

    public TaiwanReverseGeocoderService(
        ReverseGeocoderEndpoints? endpoints = null,
        string? customCacheFilePath = null)
    {
        _endpoints = endpoints ?? new ReverseGeocoderEndpoints();
        _cacheFilePath = string.IsNullOrWhiteSpace(customCacheFilePath)
            ? PortableEnvironment.GeocodeCacheFilePath
            : customCacheFilePath;

        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        };
        _http = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(Math.Clamp(_endpoints.HttpTimeoutSeconds, 3, 30))
        };
        _http.DefaultRequestHeaders.UserAgent.Clear();
        _http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "YT8KBox/1.0 (+https://github.com/JaneDe0214/ptv)");
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        _http.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", "zh-TW,zh-Hant;q=0.95,zh;q=0.8,en;q=0.5");

        LoadDiskCacheSafe();
    }

    public static string BuildGridCacheKey(double latitude, double longitude) =>
        string.Create(CultureInfo.InvariantCulture, $"{Math.Round(latitude, 4):F4},{Math.Round(longitude, 4):F4}");

    public static bool IsValidGpsCoordinate(double latitude, double longitude)
    {
        if (!double.IsFinite(latitude) || !double.IsFinite(longitude))
            return false;
        if (latitude is < -90.0 or > 90.0 || longitude is < -180.0 or > 180.0)
            return false;
        // 排除無效的 (0, 0) 空島座標
        if (Math.Abs(latitude) < 0.0001 && Math.Abs(longitude) < 0.0001)
            return false;
        return true;
    }

    public bool TryGetCachedAddress(double latitude, double longitude, out string? address)
    {
        address = null;
        if (!IsValidGpsCoordinate(latitude, longitude))
            return false;
        string key = BuildGridCacheKey(latitude, longitude);
        return _memoryCache.TryGetValue(key, out address) && !string.IsNullOrWhiteSpace(address);
    }

    /// <summary>
    /// 批次解析多個 GPS 座標為標準台灣格式地址（自動依 11 公尺格點去重、優先命中快取，並於結束時一次性原子寫回磁碟快取）
    /// </summary>
    public async Task<Dictionary<string, string>> ResolveBatchAsync(
        IEnumerable<(double Latitude, double Longitude)> coordinates,
        Action<int, int>? progressCallback = null,
        CancellationToken ct = default)
    {
        var uniqueCoords = new Dictionary<string, (double Lat, double Lon)>(StringComparer.Ordinal);
        foreach (var (lat, lon) in coordinates)
        {
            if (!IsValidGpsCoordinate(lat, lon))
                continue;
            string key = BuildGridCacheKey(lat, lon);
            uniqueCoords.TryAdd(key, (lat, lon));
        }

        var results = new Dictionary<string, string>(uniqueCoords.Count, StringComparer.Ordinal);
        if (uniqueCoords.Count == 0)
            return results;

        var pendingOnline = new List<(string Key, double Lat, double Lon)>();
        foreach (var kv in uniqueCoords)
        {
            if (_memoryCache.TryGetValue(kv.Key, out string? cached) && !string.IsNullOrWhiteSpace(cached))
            {
                results[kv.Key] = cached;
            }
            else
            {
                pendingOnline.Add((kv.Key, kv.Value.Lat, kv.Value.Lon));
            }
        }

        int totalToQuery = pendingOnline.Count;
        if (totalToQuery == 0 || !_endpoints.EnableNetwork)
            return results;

        int done = 0;
        foreach (var (key, lat, lon) in pendingOnline)
        {
            if (ct.IsCancellationRequested)
                break;

            if (IsOfflineCircuitOpen())
                break;

            string? resolved = await ResolveAddressAsync(lat, lon, ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(resolved))
            {
                results[key] = resolved;
            }

            done++;
            progressCallback?.Invoke(done, totalToQuery);
        }

        FlushCacheToDiskSafe();
        return results;
    }

    public async Task<string?> ResolveAddressAsync(double latitude, double longitude, CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0 || !IsValidGpsCoordinate(latitude, longitude))
            return null;

        string key = BuildGridCacheKey(latitude, longitude);
        if (_memoryCache.TryGetValue(key, out string? cached) && !string.IsNullOrWhiteSpace(cached))
            return cached;

        if (!_endpoints.EnableNetwork || IsOfflineCircuitOpen())
            return null;

        Task<string?> task = _inFlightQueries.GetOrAdd(key, _ => QueryOnlineAndCacheAsync(key, latitude, longitude, ct));
        try
        {
            return await task.ConfigureAwait(false);
        }
        finally
        {
            _inFlightQueries.TryRemove(key, out _);
        }
    }

    public void FlushCacheToDiskSafe()
    {
        if (Interlocked.Exchange(ref _cacheDirty, 0) == 0)
            return;

        lock (_cacheSaveLock)
        {
            try
            {
                var model = new GeocodeCacheDiskModel
                {
                    Version = CacheSchemaVersion,
                    Entries = new Dictionary<string, string>(_memoryCache, StringComparer.Ordinal)
                };
                string json = JsonSerializer.Serialize(model, CacheJsonOptions);
                string? dir = Path.GetDirectoryName(_cacheFilePath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(PortableEnvironment.ToExtendedSyntaxPath(dir));
                }
                PortableEnvironment.AtomicWriteAllText(_cacheFilePath, json, flushToDisk: false);
            }
            catch
            {
                // 忽略磁碟快取寫入失敗，不影響轉碼與 SRT 輸出
            }
        }
    }

    private void LoadDiskCacheSafe()
    {
        try
        {
            string extPath = PortableEnvironment.ToExtendedSyntaxPath(_cacheFilePath);
            if (!File.Exists(extPath))
                return;

            string json = File.ReadAllText(extPath, Encoding.UTF8);
            var model = JsonSerializer.Deserialize<GeocodeCacheDiskModel>(json, CacheJsonOptions);
            if (model != null && model.Version == CacheSchemaVersion && model.Entries != null)
            {
                foreach (var kv in model.Entries)
                {
                    if (!string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
                    {
                        _memoryCache[kv.Key] = kv.Value;
                    }
                }
            }
        }
        catch
        {
            // 快取檔損毀或不存在時安全忽略
        }
    }

    private bool IsOfflineCircuitOpen()
    {
        long until = Volatile.Read(ref _offlineCooldownUntilTick);
        if (until <= 0)
            return false;
        if (Environment.TickCount64 < until)
            return true;

        Interlocked.Exchange(ref _offlineCooldownUntilTick, 0);
        Interlocked.Exchange(ref _consecutiveNetworkFailures, 0);
        return false;
    }

    private void RecordNetworkSuccess()
    {
        Interlocked.Exchange(ref _consecutiveNetworkFailures, 0);
        Interlocked.Exchange(ref _offlineCooldownUntilTick, 0);
    }

    private void RecordNetworkFailure()
    {
        int fails = Interlocked.Increment(ref _consecutiveNetworkFailures);
        if (fails >= 3)
        {
            Volatile.Write(ref _offlineCooldownUntilTick, Environment.TickCount64 + 60_000L);
        }
    }

    private async Task<string?> QueryOnlineAndCacheAsync(string cacheKey, double lat, double lon, CancellationToken ct)
    {
        bool anyNetworkSuccess = false;
        string? formatted = null;

        // 第一道：OpenStreetMap Nominatim（含完整台灣縣市／區鄉鎮／村里／路街段巷弄／門牌號／地標）
        var (nomAddress, nomHttpOk) = await QueryNominatimAsync(lat, lon, ct).ConfigureAwait(false);
        if (nomHttpOk)
            anyNetworkSuccess = true;
        if (!string.IsNullOrWhiteSpace(nomAddress))
        {
            formatted = nomAddress;
        }
        else if (!ct.IsCancellationRequested)
        {
            // 第二道備援：BigDataCloud 免金鑰反向地理編碼（Nominatim 限流 429 或逾時時無縫接手）
            var (bdcAddress, bdcHttpOk) = await QueryBigDataCloudAsync(lat, lon, ct).ConfigureAwait(false);
            if (bdcHttpOk)
                anyNetworkSuccess = true;
            if (!string.IsNullOrWhiteSpace(bdcAddress))
            {
                formatted = bdcAddress;
            }
        }

        if (anyNetworkSuccess)
            RecordNetworkSuccess();
        else
            RecordNetworkFailure();

        if (!string.IsNullOrWhiteSpace(formatted))
        {
            _memoryCache[cacheKey] = formatted;
            Interlocked.Exchange(ref _cacheDirty, 1);
        }

        return formatted;
    }

    private async Task<(string? Address, bool NetworkSucceeded)> QueryNominatimAsync(double lat, double lon, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_endpoints.NominatimReverseBaseUrl))
            return (null, false);

        await _nominatimRateGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            int minInterval = Math.Max(0, _endpoints.NominatimMinIntervalMs);
            if (minInterval > 0)
            {
                long elapsed = Environment.TickCount64 - Volatile.Read(ref _lastNominatimRequestTick);
                if (elapsed >= 0 && elapsed < minInterval)
                {
                    await Task.Delay((int)(minInterval - elapsed), ct).ConfigureAwait(false);
                }
            }

            string url = string.Create(
                CultureInfo.InvariantCulture,
                $"{_endpoints.NominatimReverseBaseUrl}?format=jsonv2&lat={lat:F6}&lon={lon:F6}&zoom=18&addressdetails=1&accept-language=zh-TW,zh-Hant,zh,en");

            Volatile.Write(ref _lastNominatimRequestTick, Environment.TickCount64);
            using HttpResponseMessage resp = await _http.GetAsync(url, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return (null, false);
            }

            string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            string? addr = FormatNominatimJsonAsTaiwanStyleAddress(json);
            return (addr, true);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return (null, false);
        }
        finally
        {
            _nominatimRateGate.Release();
        }
    }

    private async Task<(string? Address, bool NetworkSucceeded)> QueryBigDataCloudAsync(double lat, double lon, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_endpoints.BigDataCloudReverseBaseUrl))
            return (null, false);

        try
        {
            string url = string.Create(
                CultureInfo.InvariantCulture,
                $"{_endpoints.BigDataCloudReverseBaseUrl}?latitude={lat:F6}&longitude={lon:F6}&localityLanguage=zh-Hant");

            using HttpResponseMessage resp = await _http.GetAsync(url, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return (null, false);

            string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            string? addr = FormatBigDataCloudJsonAsTaiwanStyleAddress(json);
            return (addr, true);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return (null, false);
        }
    }

    /// <summary>
    /// 將 OpenStreetMap Nominatim JSON 轉換為標準台灣郵政由大到小格式地址：
    /// 台灣範例：台灣 110 臺北市信義區西村里市府路45號（台北101）、台灣 555005 南投縣魚池鄉日月村中正路
    /// 國外範例：日本 106-0041 東京都港區 Tokyo Tower Street
    /// </summary>
    public static string? FormatNominatimJsonAsTaiwanStyleAddress(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;

        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            if (root.TryGetProperty("error", out _))
                return null;

            string rawName = GetJsonStr(root, "name");
            string category = GetJsonStr(root, "category");
            string type = GetJsonStr(root, "type");
            string displayName = GetJsonStr(root, "display_name");

            if (!root.TryGetProperty("address", out JsonElement addr) || addr.ValueKind != JsonValueKind.Object)
            {
                return string.IsNullOrWhiteSpace(displayName) ? null : ToTraditionalChinese(displayName.Trim());
            }

            string countryCode = GetJsonStr(addr, "country_code").ToLowerInvariant();
            string country = ToTraditionalChinese(GetJsonStr(addr, "country"));
            string postcode = GetJsonStr(addr, "postcode");
            string state = ToTraditionalChinese(GetJsonStr(addr, "state"));
            string province = ToTraditionalChinese(GetJsonStr(addr, "province"));
            string county = ToTraditionalChinese(GetJsonStr(addr, "county"));
            string city = ToTraditionalChinese(GetJsonStr(addr, "city"));
            string town = ToTraditionalChinese(GetJsonStr(addr, "town"));
            string municipality = ToTraditionalChinese(GetJsonStr(addr, "municipality"));
            string suburb = ToTraditionalChinese(GetJsonStr(addr, "suburb"));
            string cityDistrict = ToTraditionalChinese(GetJsonStr(addr, "city_district"));
            string neighbourhood = ToTraditionalChinese(GetJsonStr(addr, "neighbourhood"));
            string village = ToTraditionalChinese(GetJsonStr(addr, "village"));
            string quarter = ToTraditionalChinese(GetJsonStr(addr, "quarter"));
            string hamlet = ToTraditionalChinese(GetJsonStr(addr, "hamlet"));
            string road = ToTraditionalChinese(FirstNonEmpty(
                GetJsonStr(addr, "road"),
                GetJsonStr(addr, "pedestrian"),
                GetJsonStr(addr, "footway"),
                GetJsonStr(addr, "residential"),
                GetJsonStr(addr, "cycleway"),
                GetJsonStr(addr, "path")));
            string houseNumber = ToTraditionalChinese(GetJsonStr(addr, "house_number"));

            string poi = ResolveMeaningfulPoi(rawName, category, type, addr);

            if (countryCode == "tw" || country is "臺灣" or "台灣" or "中華民國")
            {
                return FormatTaiwanAddress(
                    postcode, state, county, city, town, municipality, suburb, cityDistrict,
                    neighbourhood, village, hamlet, road, houseNumber, poi, displayName);
            }

            return FormatInternationalTaiwanStyleAddress(
                countryCode, country, postcode,
                FirstNonEmpty(state, province),
                county, city, town, suburb, cityDistrict, neighbourhood, village, quarter,
                road, houseNumber, poi, displayName);
        }
        catch
        {
            return null;
        }
    }

    private static string? FormatTaiwanAddress(
        string postcode,
        string state,
        string county,
        string city,
        string town,
        string municipality,
        string suburb,
        string cityDistrict,
        string neighbourhood,
        string village,
        string hamlet,
        string road,
        string houseNumber,
        string poi,
        string displayName)
    {
        // 1. 縣市（22 縣市層級：縣優先，其次直轄市／省轄市）
        string level1 = string.Empty;
        if (!string.IsNullOrEmpty(county) && county.EndsWith('縣'))
        {
            level1 = county;
        }
        else if (!string.IsNullOrEmpty(city) && TaiwanOfficialCities.Contains(city))
        {
            level1 = city;
        }
        else if (!string.IsNullOrEmpty(state) && (state.EndsWith('市') || state.EndsWith('縣')))
        {
            level1 = state;
        }
        else if (!string.IsNullOrEmpty(city) && (city.EndsWith('市') || city.EndsWith('縣')))
        {
            level1 = city;
        }
        else if (!string.IsNullOrEmpty(county))
        {
            level1 = county;
        }

        // 2. 鄉／鎮／市／區（例如 信義區、西屯區、魚池鄉、恆春鎮、彰化市、竹北市）
        string level2 = string.Empty;
        foreach (string cand in new[] { town, suburb, city, cityDistrict, municipality })
        {
            if (string.IsNullOrEmpty(cand) || string.Equals(cand, level1, StringComparison.Ordinal))
                continue;
            if (cand.EndsWith('區') || cand.EndsWith('鄉') || cand.EndsWith('鎮') || cand.EndsWith('市'))
            {
                if (cand.EndsWith("次分區", StringComparison.Ordinal))
                    continue;
                level2 = cand;
                break;
            }
        }

        // 3. 村／里（嚴格挑選以「里」或「村」結尾的正式行政單位，避免將「信義商圈」「臺中七期」混入郵政地址）
        string level3 = string.Empty;
        foreach (string cand in new[] { neighbourhood, cityDistrict, village, suburb, hamlet })
        {
            if (string.IsNullOrEmpty(cand) ||
                string.Equals(cand, level1, StringComparison.Ordinal) ||
                string.Equals(cand, level2, StringComparison.Ordinal))
            {
                continue;
            }
            if (cand.EndsWith('里') || cand.EndsWith('村'))
            {
                level3 = cand;
                break;
            }
        }

        // 4. 門牌號碼（自動補上「號」，避免重複出現「號號」）
        string formattedHouseNo = string.Empty;
        if (!string.IsNullOrWhiteSpace(houseNumber))
        {
            string hn = houseNumber.Trim();
            if (!hn.EndsWith('號') && !hn.EndsWith('樓') && !hn.EndsWith('弄') && !hn.EndsWith('巷'))
            {
                hn += "號";
            }
            formattedHouseNo = hn;
        }

        // 組合完整台灣地址核心
        var coreSb = new StringBuilder();
        AppendDistinctSegment(coreSb, level1);
        AppendDistinctSegment(coreSb, level2);
        AppendDistinctSegment(coreSb, level3);
        AppendDistinctSegment(coreSb, road);
        if (!string.IsNullOrEmpty(formattedHouseNo))
        {
            if (coreSb.Length > 0 && !coreSb.ToString().EndsWith(formattedHouseNo, StringComparison.Ordinal))
                coreSb.Append(formattedHouseNo);
        }

        string core = coreSb.ToString().Trim();
        if (string.IsNullOrEmpty(core))
        {
            if (!string.IsNullOrWhiteSpace(displayName))
            {
                var reversed = displayName.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Reverse()
                    .Select(ToTraditionalChinese);
                core = string.Join(" ", reversed);
            }
            else
            {
                return null;
            }
        }

        var finalSb = new StringBuilder("台灣 ");
        if (!string.IsNullOrWhiteSpace(postcode))
        {
            finalSb.Append(postcode.Trim()).Append(' ');
        }
        finalSb.Append(core);

        if (!string.IsNullOrWhiteSpace(poi) &&
            !core.Contains(poi, StringComparison.OrdinalIgnoreCase))
        {
            finalSb.Append('（').Append(poi).Append('）');
        }

        return finalSb.ToString().Trim();
    }

    private static string? FormatInternationalTaiwanStyleAddress(
        string countryCode,
        string country,
        string postcode,
        string state,
        string county,
        string city,
        string town,
        string suburb,
        string cityDistrict,
        string neighbourhood,
        string village,
        string quarter,
        string road,
        string houseNumber,
        string poi,
        string displayName)
    {
        bool isEastAsia = EastAsiaBigToSmallCountries.Contains(countryCode);

        // 針對日本等國家，Nominatim 有時把「東京都」放在 display_name 而非 address.state，自動從 display_name 補撈
        if (string.IsNullOrEmpty(state) && isEastAsia && !string.IsNullOrWhiteSpace(displayName))
        {
            foreach (string part in displayName.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                string tPart = ToTraditionalChinese(part);
                if (tPart.EndsWith('都') || tPart.EndsWith('道') || tPart.EndsWith('府') || tPart.EndsWith('縣') || tPart.EndsWith('省'))
                {
                    if (!string.Equals(tPart, city, StringComparison.Ordinal) &&
                        !string.Equals(tPart, country, StringComparison.Ordinal))
                    {
                        state = tPart;
                        break;
                    }
                }
            }
        }

        var parts = new List<string>();
        void AddUnique(string val)
        {
            if (string.IsNullOrWhiteSpace(val)) return;
            string v = val.Trim();
            if (!parts.Any(p => p.Equals(v, StringComparison.OrdinalIgnoreCase) || p.Contains(v, StringComparison.OrdinalIgnoreCase)))
            {
                parts.Add(v);
            }
        }

        AddUnique(country);
        if (!string.IsNullOrWhiteSpace(postcode))
            AddUnique(postcode);

        if (isEastAsia)
        {
            var adminSb = new StringBuilder();
            AppendDistinctSegment(adminSb, state);
            AppendDistinctSegment(adminSb, county);
            AppendDistinctSegment(adminSb, city);
            AppendDistinctSegment(adminSb, town);
            AppendDistinctSegment(adminSb, suburb);
            AppendDistinctSegment(adminSb, cityDistrict);
            if (adminSb.Length > 0) AddUnique(adminSb.ToString());

            string streetPart = string.Join(" ", new[] { neighbourhood, quarter, village, road, houseNumber }.Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.OrdinalIgnoreCase));
            if (!string.IsNullOrWhiteSpace(streetPart)) AddUnique(streetPart);
        }
        else
        {
            AddUnique(state);
            AddUnique(FirstNonEmpty(city, town, county, village));
            AddUnique(FirstNonEmpty(suburb, cityDistrict, neighbourhood));
            string streetLine = !string.IsNullOrWhiteSpace(road) && !string.IsNullOrWhiteSpace(houseNumber)
                ? $"{road} {houseNumber}"
                : FirstNonEmpty(road, houseNumber);
            AddUnique(streetLine);
        }

        string joined = string.Join(" ", parts).Trim();
        if (string.IsNullOrWhiteSpace(joined))
        {
            return string.IsNullOrWhiteSpace(displayName) ? null : ToTraditionalChinese(displayName.Trim());
        }

        if (!string.IsNullOrWhiteSpace(poi) && !joined.Contains(poi, StringComparison.OrdinalIgnoreCase))
        {
            joined += $"（{poi}）";
        }

        return joined;
    }

    public static string? FormatBigDataCloudJsonAsTaiwanStyleAddress(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;

        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            string countryCode = GetJsonStr(root, "countryCode").ToLowerInvariant();
            string countryName = ToTraditionalChinese(GetJsonStr(root, "countryName"));
            string subdiv = ToTraditionalChinese(GetJsonStr(root, "principalSubdivision"));
            string city = ToTraditionalChinese(GetJsonStr(root, "city"));
            string locality = ToTraditionalChinese(GetJsonStr(root, "locality"));
            string postcode = GetJsonStr(root, "postcode");

            if (countryCode == "tw" || countryName is "臺灣" or "台灣" or "中華民國")
            {
                var sb = new StringBuilder("台灣 ");
                if (!string.IsNullOrWhiteSpace(postcode))
                    sb.Append(postcode.Trim()).Append(' ');

                var core = new StringBuilder();
                AppendDistinctSegment(core, subdiv);
                AppendDistinctSegment(core, city);
                AppendDistinctSegment(core, locality);
                if (core.Length == 0)
                    return null;
                sb.Append(core);
                return sb.ToString().Trim();
            }

            var parts = new List<string>();
            void AddIfNew(string s)
            {
                if (!string.IsNullOrWhiteSpace(s) && !parts.Any(p => p.Equals(s, StringComparison.OrdinalIgnoreCase)))
                    parts.Add(s.Trim());
            }
            AddIfNew(countryName);
            AddIfNew(postcode);
            AddIfNew(subdiv);
            AddIfNew(city);
            AddIfNew(locality);
            return parts.Count > 0 ? string.Join(" ", parts) : null;
        }
        catch
        {
            return null;
        }
    }

    private static string ResolveMeaningfulPoi(string rawName, string category, string type, JsonElement addr)
    {
        if (!string.IsNullOrWhiteSpace(type) && MundanePoiTypes.Contains(type))
            return string.Empty;

        string candidate = FirstNonEmpty(
            rawName,
            GetJsonStr(addr, "tourism"),
            GetJsonStr(addr, "historic"),
            GetJsonStr(addr, "leisure"),
            GetJsonStr(addr, "natural"),
            GetJsonStr(addr, "building"),
            GetJsonStr(addr, "amenity"),
            GetJsonStr(addr, "shop"));

        if (string.IsNullOrWhiteSpace(candidate))
            return string.Empty;

        candidate = ToTraditionalChinese(candidate.Trim());
        if (candidate.Contains("公廁", StringComparison.Ordinal) ||
            candidate.Contains("廁所", StringComparison.Ordinal) ||
            candidate.Contains("垃圾桶", StringComparison.Ordinal) ||
            string.Equals(category, "highway", StringComparison.OrdinalIgnoreCase) && candidate.EndsWith("路", StringComparison.Ordinal))
        {
            return string.Empty;
        }

        return candidate;
    }

    private static void AppendDistinctSegment(StringBuilder sb, string? segment)
    {
        if (string.IsNullOrWhiteSpace(segment))
            return;
        string clean = segment.Trim();
        if (sb.Length > 0 && sb.ToString().Contains(clean, StringComparison.OrdinalIgnoreCase))
            return;
        sb.Append(clean);
    }

    private static string FirstNonEmpty(params string[] candidates)
    {
        foreach (string c in candidates)
        {
            if (!string.IsNullOrWhiteSpace(c))
                return c.Trim();
        }
        return string.Empty;
    }

    private static string GetJsonStr(JsonElement obj, string propName) =>
        obj.TryGetProperty(propName, out JsonElement el) && el.ValueKind == JsonValueKind.String
            ? (el.GetString() ?? string.Empty).Trim()
            : string.Empty;

    /// <summary>
    /// 透過 Windows 核心 LCMapStringEx(zh-TW) 將可能出現的簡體中文字詞轉為繁體中文（零外部套件相依）
    /// </summary>
    public static string ToTraditionalChinese(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;

        try
        {
            int len = LCMapStringEx("zh-TW", LcMapTraditionalChinese, text, text.Length, null, 0, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            if (len > 0)
            {
                char[] buf = new char[len];
                int written = LCMapStringEx("zh-TW", LcMapTraditionalChinese, text, text.Length, buf, len, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                if (written > 0)
                {
                    return new string(buf, 0, written);
                }
            }
        }
        catch
        {
            // 非 Windows 或特殊字元回退原文
        }

        return text;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        FlushCacheToDiskSafe();
        _http.Dispose();
        _nominatimRateGate.Dispose();
    }
}
