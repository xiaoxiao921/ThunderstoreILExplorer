using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using AsmResolver.DotNet;

namespace ThunderstoreFetcher
{
    public class PackageVersion
    {
        [JsonPropertyName("name")]
        public string Name { get; set; }

        [JsonPropertyName("full_name")]
        public string FullName { get; set; }

        [JsonPropertyName("description")]
        public string Description { get; set; }

        [JsonPropertyName("icon")]
        public Uri Icon { get; set; }

        [JsonPropertyName("version_number")]
        public string VersionNumber { get; set; }

        [JsonPropertyName("dependencies")]
        public List<string> Dependencies { get; set; }

        [JsonPropertyName("download_url")]
        public Uri DownloadUrl { get; set; }

        [JsonPropertyName("downloads")]
        public int Downloads { get; set; }

        [JsonPropertyName("date_created")]
        public DateTime DateCreated { get; set; }

        [JsonPropertyName("website_url")]
        public string? WebsiteUrl { get; set; }

        [JsonPropertyName("is_active")]
        public bool IsActive { get; set; }

        [JsonPropertyName("uuid4")]
        public string Uuid4 { get; set; }

        [JsonPropertyName("file_size")]
        public UInt64 FileSize { get; set; }

        public string DownloadedZipPath { get; set; } = "";

        public List<string> DllFilePaths { get; set; }

        public PackageVersion()
        {
            Dependencies = new List<string>();
            DllFilePaths = new List<string>();
        }
    }

    public record Package(
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("full_name")] string FullName,
        [property: JsonPropertyName("owner")] string Owner,
        [property: JsonPropertyName("package_url")] Uri PackageUrl,
        [property: JsonPropertyName("donation_link")] string? DonationLink,
        [property: JsonPropertyName("date_created")] DateTime DateCreated,
        [property: JsonPropertyName("date_updated")] DateTime DateUpdated,
        [property: JsonPropertyName("uuid4")] string Uuid4,
        [property: JsonPropertyName("rating_score")] int RatingScore,
        [property: JsonPropertyName("is_pinned")] bool IsPinned,
        [property: JsonPropertyName("is_deprecated")] bool IsDeprecated,
        [property: JsonPropertyName("has_nsfw_content")] bool HasNsfwContent,
        [property: JsonPropertyName("categories")] List<string> Categories,
        [property: JsonPropertyName("versions")] List<PackageVersion> Versions
    );

    class Program
    {
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNameCaseInsensitive = true
        };

        static async Task<JsonElement> FetchJson(HttpClient client, string url)
        {
            using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
            response.EnsureSuccessStatusCode();

            var raw = await response.Content.ReadAsByteArrayAsync();

            byte[] decompressed;
            try
            {
                using var inputStream = new MemoryStream(raw);
                using var gzip = new GZipStream(inputStream, CompressionMode.Decompress);
                using var outputStream = new MemoryStream();
                await gzip.CopyToAsync(outputStream);
                decompressed = outputStream.ToArray();
            }
            catch (InvalidDataException)
            {
                // Not gzipped
                decompressed = raw;
            }

            return JsonSerializer.Deserialize<JsonElement>(decompressed, JsonOptions)!;
        }

        static async Task<List<Package>> FetchPackageChunks(string indexUrl)
        {
            using var client = new HttpClient();
            client.DefaultRequestHeaders.Add("Accept-Encoding", "gzip");

            var indexData = await FetchJson(client, indexUrl);

            var urls = JsonSerializer.Deserialize<List<string>>(indexData.GetRawText(), JsonOptions)!;

            var tasks = new List<Task<JsonElement>>();
            foreach (var url in urls)
            {
                tasks.Add(FetchJson(client, url));
            }

            var chunks = await Task.WhenAll(tasks);

            var allPackages = new List<Package>();
            foreach (var chunk in chunks)
            {
                var pkgs = JsonSerializer.Deserialize<List<Package>>(chunk.GetRawText(), JsonOptions);
                if (pkgs != null)
                    allPackages.AddRange(pkgs);
            }

            return allPackages;
        }

        static async Task Main()
        {
            string gameSlug = "riskofrain2";
            string indexUrl = $"https://thunderstore.io/c/{gameSlug}/api/v1/package-listing-index/";

            var packages = await FetchPackageChunks(indexUrl);

            var mods = packages.FindAll(pkg => !pkg.Categories.Contains("Modpacks"));

            var downloadDir = Path.Combine(Directory.GetCurrentDirectory(), "downloads");   
            Directory.CreateDirectory(downloadDir);

            // TODO: The whole thing can be multithreaded.

            int i = -1;
            foreach (var mod in mods)
            {
                i++;

                if (mod.IsDeprecated)
                {
                    continue;
                }

                var latestVersion = mod.Versions[0];

                // Heuristic to skip ost mods.
                if (latestVersion.FileSize > 253 * 1024 * 1024)
                {
                    Console.WriteLine($"Skipping {mod.Name} due to large file size: {latestVersion.FileSize / (1024 * 1024)} MB");
                    continue;
                }

                var fileName = $"{mod.Name}-{latestVersion.VersionNumber}.zip";
                var filePath = Path.Combine(downloadDir, fileName);
                if (!File.Exists(filePath))
                {
                    using var client = new HttpClient();
                    using var response = await client.GetAsync(latestVersion.DownloadUrl);
                    response.EnsureSuccessStatusCode();
                    await using var fileStream = new FileStream(filePath, FileMode.Create, FileAccess.Write);
                    await response.Content.CopyToAsync(fileStream);
                    Console.WriteLine($"Downloaded: {fileName} ({i} / {mods.Count})");
                }

                latestVersion.DownloadedZipPath = filePath;
            }

            foreach (var mod in mods)
            {
                var latestVersion = mod.Versions[0];

                if (!string.IsNullOrWhiteSpace(latestVersion.DownloadedZipPath))
                {
                    //Console.WriteLine($"Processing {mod.Name}...");

                    using var zipStream = new FileStream(latestVersion.DownloadedZipPath, FileMode.Open, FileAccess.Read);
                    using var archive = new ZipArchive(zipStream, ZipArchiveMode.Read);

                    bool hasDll = archive.Entries.Any(entry =>
                        entry.FullName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase));

                    if (hasDll)
                    {
                        var extractDir = Path.Combine(
                            Path.GetDirectoryName(latestVersion.DownloadedZipPath)!,
                            Path.GetFileNameWithoutExtension(latestVersion.DownloadedZipPath)
                        );

                        if (!Directory.Exists(extractDir))
                        {
                            Directory.CreateDirectory(extractDir);
                            archive.ExtractToDirectory(extractDir);
                            Console.WriteLine($"Extracted {mod.Name} to {extractDir}");
                        }
                        else
                        {
                            //Console.WriteLine($"Already extracted: {extractDir}");
                        }

                        // Collect DLL paths from extracted directory
                        var dllFiles = Directory.GetFiles(extractDir, "*.dll", SearchOption.AllDirectories);
                        latestVersion.DllFilePaths.AddRange(dllFiles);

                        foreach (var dllPath in dllFiles)
                        {
                            try
                            {
                                var module = ModuleDefinition.FromFile(dllPath);

                                bool referencesR2Api = module
                                    .GetImportedTypeReferences()    
                                    .Any(t => {
                                        if (t.FullName.Contains("LightReplacement"))
                                        {
                                            Console.WriteLine(module.Name + " references LightReplacement");

                                            return true;
                                        }
                                        return false;
                                        });
                            }
                            catch (Exception ex)
                            {
                                Console.WriteLine($"Failed to explore {dllPath}: {ex.Message}");
                            }
                        }

                    }
                }
                else
                {
                    //Console.WriteLine($"File not found for {mod.Name}: {latestVersion.DownloadedZipPath}");
                }
            }
        }
    }
}
