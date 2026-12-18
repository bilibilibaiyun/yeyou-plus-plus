using System;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace YeyouPlusPlus
{
    /// <summary>一次天气查询的结果。</summary>
    public sealed class WeatherInfo
    {
        public string City;
        public double Temperature;
        public int WeatherCode;
        public DateTime FetchedUtc;
    }

    /// <summary>
    /// 主页右上角天气：先由 ip-api 按 IP 得到城市与经纬度，
    /// 再由 open-meteo 得到当前温度与天气代码；结果缓存到数据目录，30 分钟内不重复请求。
    /// 任何一步失败都静默返回 null（调用方隐藏天气控件），不弹任何提示。
    /// </summary>
    public static class HomeWeatherService
    {
        private const string CacheFileName = "weather-cache.json";
        private static readonly TimeSpan CacheLifetime = TimeSpan.FromMinutes(30);
        private static readonly SemaphoreSlim Gate = new SemaphoreSlim(1, 1);
        private static HttpClient client;

        private static string CachePath
        {
            get { return Path.Combine(AppPaths.DataDir, CacheFileName); }
        }

        private static HttpClient Client
        {
            get
            {
                if (client == null)
                {
                    client = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
                    client.DefaultRequestHeaders.UserAgent.ParseAdd("YeyouPlusPlus/1.0");
                }
                return client;
            }
        }

        /// <summary>
        /// 获取天气（优先读 30 分钟内的缓存；否则后台联网刷新）。
        /// 同一时间只允许一个请求在飞，后来者等待其结果。
        /// </summary>
        public static async Task<WeatherInfo> GetAsync()
        {
            await Gate.WaitAsync().ConfigureAwait(false);
            try
            {
                var cached = ReadCache();
                if (cached != null && DateTime.UtcNow - cached.FetchedUtc < CacheLifetime)
                {
                    return cached;
                }
                var fresh = await FetchAsync().ConfigureAwait(false);
                if (fresh != null)
                {
                    WriteCache(fresh);
                }
                return fresh;
            }
            catch
            {
                return null;
            }
            finally
            {
                Gate.Release();
            }
        }

        /// <summary>按 WMO 天气代码归并为晴 / 少云 / 阴 / 雨 / 雪 / 雷暴几种图标类型。</summary>
        public static string KindFor(int code)
        {
            if (code == 0)
            {
                return "clear";
            }
            if (code <= 2)
            {
                return "partly";
            }
            if (code <= 48)
            {
                return "cloud";
            }
            if (code >= 95)
            {
                return "thunder";
            }
            if ((code >= 71 && code <= 77) || code == 85 || code == 86)
            {
                return "snow";
            }
            return "rain";
        }

        private static async Task<WeatherInfo> FetchAsync()
        {
            // 第一步：IP 定位城市与经纬度。
            var geoText = await Client.GetStringAsync(
                "http://ip-api.com/json/?lang=zh-CN&fields=status,city,lat,lon").ConfigureAwait(false);
            var geo = JObject.Parse(geoText);
            if ((string)geo["status"] != "success")
            {
                return null;
            }
            var lat = (double?)geo["lat"];
            var lon = (double?)geo["lon"];
            var city = (string)geo["city"];
            if (lat == null || lon == null || string.IsNullOrWhiteSpace(city))
            {
                return null;
            }

            // 第二步：按经纬度取当前天气。
            var url = "https://api.open-meteo.com/v1/forecast?latitude=" +
                      lat.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) +
                      "&longitude=" + lon.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) +
                      "&current=temperature_2m,weather_code&timezone=auto";
            var weatherText = await Client.GetStringAsync(url).ConfigureAwait(false);
            var current = JObject.Parse(weatherText)["current"];
            if (current == null)
            {
                return null;
            }
            var temp = (double?)current["temperature_2m"];
            var code = (int?)current["weather_code"];
            if (temp == null || code == null)
            {
                return null;
            }

            return new WeatherInfo
            {
                City = city.Trim(),
                Temperature = temp.Value,
                WeatherCode = code.Value,
                FetchedUtc = DateTime.UtcNow
            };
        }

        private static WeatherInfo ReadCache()
        {
            try
            {
                if (!File.Exists(CachePath))
                {
                    return null;
                }
                var info = JsonConvert.DeserializeObject<WeatherInfo>(File.ReadAllText(CachePath));
                return string.IsNullOrWhiteSpace(info?.City) ? null : info;
            }
            catch
            {
                return null;
            }
        }

        private static void WriteCache(WeatherInfo info)
        {
            try
            {
                Directory.CreateDirectory(AppPaths.DataDir);
                File.WriteAllText(CachePath, JsonConvert.SerializeObject(info));
            }
            catch
            {
                // 缓存写入失败不影响展示。
            }
        }
    }
}
