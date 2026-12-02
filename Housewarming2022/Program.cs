using Accord.MachineLearning;
using LifxCloud.NET;
using LifxCloud.NET.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.Json;
using SpotifyAPI.Web;
using SpotifyAPI.Web.Auth;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using static LifxCloud.NET.LifxCloudClient;
using Color = System.Drawing.Color;

namespace Housewarming2022
{
    class Program
    {
        private static EmbedIOAuthServer _server;

        static string LifxAppToken = "";
        static string SpotifyClientID = "";
        static string SpotifySecret = "";
        static string SpotifyDevice = "";
        static string SpotifyPlaylist = "";

        static LightRig Rig;

        static async Task Main(string[] args)
        {
            var builder = new ConfigurationBuilder().AddJsonFile("appSettings.json")
                            .AddEnvironmentVariables();
            var configurationRoot = builder.Build();
            LifxAppToken = configurationRoot["LifxAppToken"];
            SpotifyClientID = configurationRoot["SpotifyClientID"];
            SpotifySecret = configurationRoot["SpotifySecret"];
            SpotifyDevice = configurationRoot["SpotifyDevice"];
            SpotifyPlaylist = configurationRoot["SpotifyPlaylist"];

            // Resolve every configured light against the LIFX account before starting Spotify,
            // so a wrong label fails immediately instead of mid-party.
            LifxCloudClient lifxClient = await CreateAsync(LifxAppToken);
            List<Light> lights = await lifxClient.ListLights();
            Console.WriteLine("Lights on this LIFX account:");
            foreach (Light l in lights)
            {
                Console.WriteLine($"  '{l.Label}'  ({l.ProductName}, id {l.Id}, {(l.IsConnected ? "connected" : "OFFLINE")})");
            }
            Rig = LightRig.Resolve(configurationRoot.GetSection("Lights"), lights);

            SpotifyClientConfig config = SpotifyClientConfig.CreateDefault();
            OAuthClient oAuthClient = new OAuthClient(config);

            _server = new EmbedIOAuthServer(new Uri("http://127.0.0.1:5000/callback"), 5000);
            await _server.Start();

            _server.AuthorizationCodeReceived += OnAuthorizationCodeReceived;

            var request = new LoginRequest(_server.BaseUri, SpotifyClientID, LoginRequest.ResponseType.Code)
            {
                Scope = new List<string> {
                            Scopes.UgcImageUpload,
                            Scopes.UserReadRecentlyPlayed ,
                            Scopes.UserReadPlaybackPosition,
                            Scopes.UserTopRead ,
                            Scopes.UserLibraryRead ,
                            Scopes.UserLibraryModify,
                            Scopes.PlaylistModifyPrivate ,
                            Scopes.PlaylistReadPrivate ,
                            Scopes.UserFollowRead ,
                            Scopes.PlaylistModifyPublic ,
                            Scopes.UserReadPrivate ,
                            Scopes.UserReadEmail ,
                            Scopes.AppRemoteControl ,
                            Scopes.Streaming ,
                            Scopes.UserReadCurrentlyPlaying ,
                            Scopes.UserModifyPlaybackState ,
                            Scopes.UserReadPlaybackState ,
                            Scopes.PlaylistReadCollaborative ,
                            Scopes.UserFollowModify
                        }
            };
            var uri = request.ToUri();
            BrowserUtil.Open(uri);

            Thread.Sleep(99930000);
        }

        private static async Task OnAuthorizationCodeReceived(object sender, AuthorizationCodeResponse response)
        {
            LifxCloudClient lifxClient = await CreateAsync(LifxAppToken);

            await _server.Stop();

            var config = SpotifyClientConfig.CreateDefault();
            OAuthClient oAuthClient = new OAuthClient(config);
            var tokenResponse = await oAuthClient.RequestToken(
              new AuthorizationCodeTokenRequest(
                SpotifyClientID, SpotifySecret, response.Code, new Uri("http://127.0.0.1:5000/callback")
              )
            );
            string SpotifyAccessToken = tokenResponse.AccessToken;
            string SpotifyRefreshToken = tokenResponse.RefreshToken;

            SpotifyClient spotify = new SpotifyClient(tokenResponse.AccessToken);

            Console.WriteLine("Spotify login OK.");

            try
            {
                DeviceResponse devices = await spotify.Player.GetAvailableDevices();
                Console.WriteLine("Spotify devices: " + string.Join(", ", devices.Devices.Select(d => $"'{d.Name}'")));
                Device device = devices.Devices.FirstOrDefault(s => s.Name == SpotifyDevice);

                // Spotify returns playlists one page at a time, so walk every page.
                IList<FullPlaylist> playlists = await spotify.PaginateAll(await spotify.Playlists.CurrentUsers());
                FullPlaylist playlist = playlists.FirstOrDefault(s => s.Name == SpotifyPlaylist);

                if (device == null)
                {
                    Console.WriteLine($"Spotify device '{SpotifyDevice}' not found. Open Spotify on it so it shows up, or fix SpotifyDevice in appSettings.json.");
                }
                else if (playlist == null)
                {
                    Console.WriteLine($"Playlist '{SpotifyPlaylist}' not found among your {playlists.Count} playlists.");
                }
                else
                {
                    await spotify.Player.ResumePlayback(new PlayerResumePlaybackRequest()
                    {
                        DeviceId = device.Id,
                        ContextUri = playlist.Uri
                    });
                    Console.WriteLine($"Playing '{playlist.Name}' on '{device.Name}'.");
                }
            }
            catch (Exception err)
            {
                Console.WriteLine("Couldn't start playback: " + err.Message);
            }

            // do calls with Spotify and save token?
            SyncLights(lifxClient, spotify, oAuthClient, SpotifyRefreshToken);
        }

        public static async Task<Bitmap> GetBitmapFromUrlAsync(string url)
        {
            using (HttpClient client = new HttpClient())
            {
                // Download the image data as a byte array
                byte[] imageData = await client.GetByteArrayAsync(url);

                // Create a memory stream from the downloaded data
                using (MemoryStream ms = new MemoryStream(imageData))
                {
                    // Create and return a Bitmap from the memory stream
                    return new Bitmap(ms);
                }
            }
        }

        static async void SyncLights(LifxCloudClient lifxClient, SpotifyClient spotify, OAuthClient oAuthClient, string SpotifyRefreshToken)
        {
            Dictionary<string, List<Color>> tops = new Dictionary<string, List<Color>>();
            Dictionary<string, List<Color>> bottoms = new Dictionary<string, List<Color>>();
            Dictionary<string, List<Color>> benchstrips = new Dictionary<string, List<Color>>();
            CurrentlyPlaying runningTrack = null;

            while (true)
            {
                CurrentlyPlaying currentTrack = null;
                //Get current track
                try
                {
                    currentTrack = await spotify.Player.GetCurrentlyPlaying(new PlayerCurrentlyPlayingRequest(PlayerCurrentlyPlayingRequest.AdditionalTypes.Track));

                }
                catch (Exception err)
                {
                    if (err.Message.ToLower().Contains("expired"))
                    {
                        var tokenResponse = await oAuthClient.RequestToken(new AuthorizationCodeRefreshRequest(SpotifyClientID, SpotifySecret, SpotifyRefreshToken));

                        spotify = new SpotifyClient(tokenResponse.AccessToken);
                    }
                }

                if (currentTrack == null || (runningTrack != null && (runningTrack.Item as FullTrack).Id == (currentTrack.Item as FullTrack).Id))
                {
                    Thread.Sleep(1000);
                    continue;
                }
                runningTrack = currentTrack;
                Console.WriteLine($"Now playing: {(runningTrack.Item as FullTrack).Name} - {(runningTrack.Item as FullTrack).Artists.First().Name}");

                var artist = await spotify.Artists.Get((runningTrack.Item as FullTrack).Artists.First().Id);

                //Get album art
                string imageURL = (runningTrack.Item as FullTrack).Album.Images.First().Url;

                //Get artist art
                string bottomImageURL = artist.Images.Count > 0 ? artist.Images.First().Url : imageURL;

                //Get album art bitmap
                Stopwatch sw = new Stopwatch();
                sw.Start();

                if (!tops.ContainsKey(imageURL))
                {
                    Bitmap albumArt = new Bitmap(await GetBitmapFromUrlAsync(imageURL), new Size(200, 200));

                    // Lounge and TV strip lights should be based on top half of album art
                    Task<List<Color>> t1 = GetTopPrimaryColoursAsync(albumArt);
                    Task<List<Color>> t2 = GetBottomPrimaryColoursAsync(albumArt);
                    List<Color> topColours = await t1;
                    tops.Add(imageURL, topColours);

                    // Kitchen, bench strip and dining room lights should be based on bottom half of album art
                    List<Color> bottomColours = await t2;
                    bottoms.Add(imageURL, bottomColours);
                }
                if (!benchstrips.ContainsKey(bottomImageURL))
                {
                    Bitmap artistArt = new Bitmap(await GetBitmapFromUrlAsync(bottomImageURL), new Size(200, 200));

                    // Lounge and TV strip lights should be based on top half of album art
                    Task<List<Color>> t2 = GetBottomPrimaryColoursAsync(artistArt);

                    // Kitchen, bench strip and dining room lights should be based on bottom half of album art
                    List<Color> bottomArtistColours = await t2;
                    benchstrips.Add(bottomImageURL, bottomArtistColours);
                }
                Console.WriteLine("Art processed in ms: " + sw.ElapsedMilliseconds);

                //Set lights
                string[] topColourStrings = new string[8];
                string[] bottomColourStrings = new string[8];
                string[] bottomArtistColourStrings = new string[8];
                for (int i = 0; i < 8; i++)
                {
                    // Length of tops and bottoms may be less than 8. If so, reiterate through the array
                    topColourStrings[i] = ToHex(tops[imageURL][i % tops[imageURL].Count]);
                    bottomColourStrings[i] = ToHex(bottoms[imageURL][i % bottoms[imageURL].Count]);
                    bottomArtistColourStrings[i] = ToHex(benchstrips[bottomImageURL][i % benchstrips[bottomImageURL].Count]);
                }

                double targetBrightness = Math.Max(0.6, Math.Min(0.6 + (DateTime.Now.Hour - 16) * 0.2, 1));
                double duration = 1;

                List<Task> updates = new List<Task>();
                void Set(Selector selector, string colour) => updates.Add(lifxClient.SetState(selector, new SetStateRequest()
                {
                    Brightness = targetBrightness,
                    Color = colour,
                    Duration = duration,
                    Fast = true
                }));

                // TV strip (top half of album art): dominant colour in the middle, next two at either end.
                // Skipped while no label is configured for it (strip not delivered yet).
                if (Rig.TvStrip != null)
                {
                    string[] tvColours = { topColourStrings[1], topColourStrings[0], topColourStrings[2] };
                    List<string> tvSegments = Rig.TvStrip.Segments(new[] { 1, 2, 1 });
                    for (int i = 0; i < tvSegments.Count; i++)
                    {
                        Set(Rig.TvStrip.ZoneSelector(tvSegments[i]), tvColours[i]);
                    }
                }

                // Lounge bulbs (top half of album art)
                for (int i = 0; i < Rig.LoungeBulbs.Count; i++)
                {
                    Set(new Selector.LightId(Rig.LoungeBulbs[i].Id), topColourStrings[i]);
                }

                // Corridor bulb: least vibrant of the top colours, as a softer lead-in to the lounge
                Set(new Selector.LightId(Rig.Corridor.Id), ToHex(tops[imageURL].Last()));

                // Kitchen cabinet strip: zone 0 is the end nearest the TV, so it starts with the bottom half of
                // the album art (blending into the TV strip) and fades into artist colours at the far end.
                string[] kitchenColours =
                {
                    bottomColourStrings[0], bottomColourStrings[1], bottomColourStrings[2], bottomColourStrings[3],
                    bottomArtistColourStrings[2], bottomArtistColourStrings[1], bottomArtistColourStrings[0]
                };
                List<string> kitchenSegments = Rig.KitchenStrip.Segments(Enumerable.Repeat(1, kitchenColours.Length).ToArray());
                for (int i = 0; i < kitchenSegments.Count; i++)
                {
                    Set(Rig.KitchenStrip.ZoneSelector(kitchenSegments[i]), kitchenColours[i]);
                }

                try
                {
                    await Task.WhenAll(updates);
                }
                catch (Exception err)
                {
                    Console.WriteLine("LIFX update failed: " + err.Message);
                }
            }
        }

        static string ToHex(Color c) => c.ToArgb().ToString("X8").Substring(2);

        public static async Task<List<Color>> GetTopPrimaryColoursAsync(Bitmap bitmap)
        {
            return await GetPrimaryColours(bitmap, true);
        }

        public static async Task<List<Color>> GetBottomPrimaryColoursAsync(Bitmap bitmap)
        {
            return await GetPrimaryColours(bitmap, false);
        }

        private static async Task<List<Color>> GetPrimaryColours(Bitmap bitmap, bool top)
        {
            Stopwatch sw = new Stopwatch();
            sw.Start();

            // Lock the bitmap's bits
            BitmapData bmpData = bitmap.LockBits(new Rectangle(0, top ? 0 : bitmap.Height / 2, bitmap.Width, bitmap.Height / 2), ImageLockMode.ReadOnly, bitmap.PixelFormat);

            int bytesPerPixel = System.Drawing.Image.GetPixelFormatSize(bitmap.PixelFormat) / 8;
            int byteCount = bmpData.Stride * (bitmap.Height / 2);
            byte[] pixels = new byte[byteCount];

            // Copy the RGB values into the array
            System.Runtime.InteropServices.Marshal.Copy(bmpData.Scan0, pixels, 0, byteCount);

            // Unlock the bits
            bitmap.UnlockBits(bmpData);

            // Prepare the data for k-means
            double[][] pixelData = new double[bitmap.Width * bitmap.Height / 2][];
            int index = 0;
            for (int y = 0; y < bitmap.Height / 2; y++)
            {
                for (int x = 0; x < bitmap.Width; x++)
                {
                    int i = (y * bmpData.Stride) + (x * bytesPerPixel);
                    byte b = pixels[i];
                    byte g = pixels[i + 1];
                    byte r = pixels[i + 2];

                    pixelData[index++] = [r / 255.0, g / 255.0, b / 255.0];
                }
            }

            // Apply k-means clustering
            KMeans kmeans = new KMeans(8);
            KMeansClusterCollection clusters = kmeans.Learn(pixelData);

            // Create a list to store colors and their vibrancy
            List<Tuple<Color, double>> vibrantColors = new List<Tuple<Color, double>>();

            foreach (var cluster in clusters.Where(s => s.Proportion > 0.038))
            {
                var color = Color.FromArgb(
                    (int)(cluster.Centroid[0] * 255),
                    (int)(cluster.Centroid[1] * 255),
                    (int)(cluster.Centroid[2] * 255)
                );

                double vibrancy = CalculateVibrancy(color);

                // Add the color and its vibrancy to the list
                vibrantColors.Add(Tuple.Create(color, vibrancy));
            }

            // Sort the colors by vibrancy in descending order
            vibrantColors = vibrantColors.OrderByDescending(c => c.Item2).ToList();

            // Take the top 6 most vibrant colors
            List<Color> topVibrantColors = vibrantColors.Take(8).Select(c => c.Item1).ToList();
            if (top)
            {
                Console.WriteLine("Top colors:");
            }
            else
            {
                Console.WriteLine("Bottom colors:");
            }

            foreach (var color in topVibrantColors)
            {
                PrintColorSquare(color);
                Console.WriteLine();
            }

            Console.WriteLine();

            // Return the top 6 most vibrant colors
            return topVibrantColors;
        }

        public static double CalculateVibrancy(Color color)
        {
            // Vibrancy is influenced by the saturation and brightness of the color
            double r = color.R / 255.0;
            double g = color.G / 255.0;
            double b = color.B / 255.0;

            double max = Math.Max(r, Math.Max(g, b));
            double min = Math.Min(r, Math.Min(g, b));
            double chroma = max - min;

            // Return the chroma (a measure of color intensity) as a proxy for vibrancy
            return chroma;
        }

        public static void PrintColorSquare(Color color)
        {
            // Convert color to RGB
            int r = color.R;
            int g = color.G;
            int b = color.B;

            // Use ANSI escape codes to set the background color
            Console.Write($"\x1b[48;2;{r};{g};{b}m  \x1b[0m");
            Console.Write($"\x1b[48;2;{r};{g};{b}m  \x1b[0m");
            Console.Write($"\x1b[48;2;{r};{g};{b}m  \x1b[0m");
        }
    }
}
