using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Playwright;

namespace OpenAiEATrader;

public static class TradingViewCapture
{
    // Mappe hvor Playwright gemmer cookies / login-session
    private const string UserDataDir = "tv_profile";

    /// <summary>
    /// KØRES KUN ÉN GANG:
    /// Åbner TradingView i en Playwright-browser så du kan logge ind manuelt.
    /// Når du er logget ind og har adgang til dit chart, trykker du ENTER i konsollen.
    /// Cookies gemmes i tv_profile, som genbruges efterfølgende.
    /// </summary>
    public static async Task InitLoginAsync(string chartUrl)
    {
        using var playwright = await Playwright.CreateAsync();

        var browser = await playwright.Chromium.LaunchPersistentContextAsync(
            UserDataDir,
            new BrowserTypeLaunchPersistentContextOptions
            {
                Headless = true, // vi vil se vinduet første gang
                ViewportSize = new() { Width = 1600, Height = 900 }
            });

        var page = browser.Pages.FirstOrDefault() ?? await browser.NewPageAsync();

        await page.GotoAsync(chartUrl, new PageGotoOptions
        {
            WaitUntil = WaitUntilState.NetworkIdle
        });

        Console.WriteLine();
        Console.WriteLine("TradingView er åbnet i Playwright-browseren.");
        Console.WriteLine("1) Log ind med din normale bruger.");
        Console.WriteLine("2) Sørg for at du kan se dit chart.");
        Console.WriteLine("3) Når alt virker, tryk ENTER her i konsollen.");
        Console.WriteLine();

        Console.ReadLine();

        await browser.CloseAsync();
    }

    /// <summary>
    /// Hjælper: tilføj ?interval= til chart-URL for en given timeframe-kode.
    /// Eksempler: \"5\" = 5m, \"15\" = 15m, \"60\" = 1H, \"240\" = 4H, \"D\" = 1D.
    /// </summary>
    private static string BuildUrlForTimeframe(string baseUrl, string timeframeCode)
    {
        if (string.IsNullOrWhiteSpace(timeframeCode))
            return baseUrl;

        // Hvis der allerede er query-string, tilføj &interval=
        var separator = baseUrl.Contains("?") ? "&" : "?";
        return $"{baseUrl}{separator}interval={timeframeCode}";
    }

    /// <summary>
    /// Tager screenshots for flere timeframes i samme TradingView-layout.
    /// Returnerer en dictionary: timeframeCode -> fuld sti til PNG-fil.
    /// </summary>
    public static async Task<Dictionary<string, string>> CaptureMultipleTimeframesAsync(
        string chartUrl,
        string outputFolder,
        params string[] timeframeCodes)
    {
        if (timeframeCodes == null || timeframeCodes.Length == 0)
            throw new ArgumentException("Der skal angives mindst én timeframe-kode.", nameof(timeframeCodes));

        Directory.CreateDirectory(outputFolder);

        using var playwright = await Playwright.CreateAsync();

        // Brug PERSISTENT context så login-cookies genbruges
        var browser = await playwright.Chromium.LaunchPersistentContextAsync(
            UserDataDir,
            new BrowserTypeLaunchPersistentContextOptions
            {
                Headless = true, // kan sættes til true når du er tryg ved det
                ViewportSize = new() { Width = 1600, Height = 900 }
            });

        var page = browser.Pages.FirstOrDefault() ?? await browser.NewPageAsync();

        var result = new Dictionary<string, string>();

        foreach (var tf in timeframeCodes)
        {
            var urlWithTf = BuildUrlForTimeframe(chartUrl, tf);

            // Naviger til URL for denne timeframe
            await page.GotoAsync(urlWithTf, new PageGotoOptions
            {
                WaitUntil = WaitUntilState.Load, // undgå NetworkIdle-timeouts
                Timeout = 60000
            });

            // Giv TradingView lidt tid til at tegne indikatorer m.m.
            await page.WaitForTimeoutAsync(4000);

            var safeTf = tf.Replace(":", "_");
            var fileName = $"chart_{safeTf}_{DateTime.UtcNow:yyyyMMdd_HHmmss}.png";
            var fullPath = Path.Combine(outputFolder, fileName);

            await page.ScreenshotAsync(new PageScreenshotOptions
            {
                Path = fullPath,
                FullPage = true
            });

            result[tf] = fullPath;
            Console.WriteLine($"Screenshot for timeframe {tf} gemt som: {fullPath}");
        }

        await browser.CloseAsync();
        return result;
    }

    /// <summary>
    /// Tager screenshots for alle timeframes og returnerer dem i hukommelsen.
    /// Key = timeframe (f.eks. "5", "15", "60"), Value = PNG byte[]
    /// </summary>
    public static async Task<Dictionary<string, byte[]>> CaptureMultipleTimeframesToMemoryAsync(
        string chartUrl,
        string[] timeframeCodes)
    {
        var result = new Dictionary<string, byte[]>();

        // Sørger for at mappen til Playwright-profilen findes
        Directory.CreateDirectory(UserDataDir);

        using var playwright = await Playwright.CreateAsync();

        // Brug samme persistent profil som ved InitLoginAsync – så er du allerede logget ind
        var browser = await playwright.Chromium.LaunchPersistentContextAsync(
            UserDataDir,
            new BrowserTypeLaunchPersistentContextOptions
            {
                Headless = true, // sæt til false hvis du vil se browseren
                ViewportSize = new() { Width = 1600, Height = 900 }
            });

        var page = browser.Pages.FirstOrDefault() ?? await browser.NewPageAsync();

        foreach (var tf in timeframeCodes)
        {
            // Byg URL med korrekt timeframe (samme helper som fil-versionen bruger)
            var urlWithTf = BuildUrlForTimeframe(chartUrl, tf);

            // Her var det tidligere NetworkIdle som kan hænge → vi bruger Load i stedet
            await page.GotoAsync(urlWithTf, new PageGotoOptions
            {
                WaitUntil = WaitUntilState.Load,
                Timeout = 60000   // 60 sekunder for en sikkerheds skyld
            });

            // Lille pause så indikatorer osv. er færdig med at tegne
            await page.WaitForTimeoutAsync(4000);

            // Screenshot direkte til memory (byte[]) i stedet for fil
            byte[] pngBytes = await page.ScreenshotAsync(new PageScreenshotOptions
            {
                FullPage = true
            });

            result[tf] = pngBytes;
        }

        await browser.CloseAsync();
        return result;
    }

}
