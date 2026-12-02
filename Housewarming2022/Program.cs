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

        // Run with --keep-music to sync the lights to whatever is already playing instead of starting the party playlist
        static bool KeepMusic;

        static async Task Main(string[] args)
        {
            KeepMusic = args.Contains("--keep-music");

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

            if (KeepMusic)
            {
                Console.WriteLine("--keep-music: following whatever is already playing.");
            }
            else
            {
                await StartPartyPlaylist(spotify);
            }

            SyncLights(lifxClient, spotify, oAuthClient, SpotifyRefreshToken);
        }

        static async Task StartPartyPlaylist(SpotifyClient spotify)
        {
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

                string imageURL = (runningTrack.Item as FullTrack).Album.Images.First().Url;

                Stopwatch sw = new Stopwatch();
                sw.Start();
                if (!tops.ContainsKey(imageURL))
                {
                    Bitmap albumArt = new Bitmap(await GetBitmapFromUrlAsync(imageURL), new Size(200, 200));
                    Task<List<Color>> top = GetTopPrimaryColoursAsync(albumArt);
                    Task<List<Color>> bottom = GetBottomPrimaryColoursAsync(albumArt);
                    tops.Add(imageURL, await top);
                    bottoms.Add(imageURL, await bottom);
                }
                Console.WriteLine("Art processed in ms: " + sw.ElapsedMilliseconds);

                // Up to 8 accents per half, best first; when the art yields fewer, cycle through what it has.
                // Entirely grey art yields none, and every light stays plain warm white (null accent).
                Color?[] Cycle(List<Color> accents) => Enumerable.Range(0, 8)
                    .Select(i => accents.Count == 0 ? (Color?)null : accents[i % accents.Count]).ToArray();
                Color?[] topColours = Cycle(tops[imageURL]);
                Color?[] bottomColours = Cycle(bottoms[imageURL]);

                double targetBrightness = PartyBrightness;
                double duration = TransitionSeconds;

                List<Task> updates = new List<Task>();
                void Set(Selector selector, string colour, double? brightness = null) => updates.Add(lifxClient.SetState(selector, new SetStateRequest()
                {
                    Brightness = brightness ?? targetBrightness,
                    Color = colour,
                    Duration = duration,
                    // Not "fast": with it, the LIFX Everyday bulbs jump to the new colour instead of fading
                    Fast = false
                }));

                // The room stays warm white; album art only tints it. See Accent() for how strength works.

                // TV strip frames the album art on screen, so it carries the strongest accent:
                // dominant colour in the middle, next two at either end.
                // Skipped while no label is configured for it (strip not delivered yet).
                if (Rig.TvStrip != null)
                {
                    Color?[] tvColours = { topColours[1], topColours[0], topColours[2] };
                    List<string> tvSegments = Rig.TvStrip.Segments(new[] { 1, 2, 1 });
                    for (int i = 0; i < tvSegments.Count; i++)
                    {
                        Set(Rig.TvStrip.ZoneSelector(tvSegments[i]), Accent(tvColours[i], TvStripAccent));
                    }
                }

                // Lounge bulbs: warm white with a light tint of the two most vibrant album colours
                for (int i = 0; i < Rig.LoungeBulbs.Count; i++)
                {
                    Set(new Selector.LightId(Rig.LoungeBulbs[i].Id), Accent(topColours[i], BulbAccent), Rig.BrightnessFor(Rig.LoungeBulbs[i], targetBrightness));
                }

                // Corridor bulb: lead-in to the lounge, only the faintest tint
                Set(new Selector.LightId(Rig.Corridor.Id), Accent(topColours[2], CorridorAccent), Rig.BrightnessFor(Rig.Corridor, targetBrightness));

                // Kitchen cabinet strip: two soft pools of colour on a warm white strip, one from the image's best
                // accent and one from the bottom half's. Each song puts them somewhere new, roughly opposite each
                // other, so over an evening the colour moves along the whole cabinet instead of sitting in one corner.
                int zones = Rig.KitchenStrip.Zones;
                int firstCentre = PoolPlacement.Next(zones);
                int secondCentre = (firstCentre + zones / 2 + PoolPlacement.Next(-zones / 8, zones / 8 + 1) + zones) % zones;
                var pools = new[]
                {
                    (Centre: firstCentre, Colour: topColours[0], Peak: KitchenPoolAccents[0]),
                    (Centre: secondCentre, Colour: bottomColours[0], Peak: KitchenPoolAccents[1]),
                };
                for (int zone = 0; zone < zones; zone++)
                {
                    // Each zone takes whichever pool tints it most; strength falls off linearly from the pool centre
                    var strongest = pools
                        .Select(p => (p.Colour, Strength: p.Peak * Math.Max(0, 1 - Math.Abs(zone - p.Centre) / KitchenPoolRadius)))
                        .OrderByDescending(p => p.Strength)
                        .First();
                    Set(Rig.KitchenStrip.ZoneSelector($"{zone}-{zone}"), Accent(strongest.Colour, Math.Round(strongest.Strength, 2)));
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

        // Base white for every light, and how strongly an accent tints it (0 = plain warm white, 1 = full colour)
        const int WarmKelvin = 2200;
        const double PartyBrightness = 0.8;
        // How long each light takes to fade to the new song's colours
        const double TransitionSeconds = 4;
        const double TvStripAccent = 0.4;
        const double BulbAccent = 0.18;
        const double CorridorAccent = 0.08;
        // Kitchen strip pools: peak tint of the first and second pool, and how many zones each reaches either side
        static readonly double[] KitchenPoolAccents = { 0.3, 0.2 };
        const double KitchenPoolRadius = 4;
        static readonly Random PoolPlacement = new Random();

        // Choosing accents: the amber hue of warm white, how much a warm colour still counts next to a
        // contrasting one, and how saturated a colour must be to count as a hue rather than grey
        const double WarmHue = 30;
        const double WarmHueBias = 0.25;
        const double MinAccentSaturation = 0.1;
        const double MinAccentChroma = 0.04;

        // The LIFX Everyday bulbs switch into a separate white mode at exactly zero saturation, and that switch
        // jumps instead of fading. "Plain" warm white is therefore a barely-visible amber tint, never zero.
        const double PlainWhiteSaturation = 0.02;

        /// <summary>
        /// LIFX colour for warm white tinted towards the accent's hue at a fixed strength, so a muted but
        /// clearly-hued colour (like a blue-grey sky) still shows. No accent, or a tint too faint to see,
        /// means plain warm white.
        /// </summary>
        static string Accent(Color? c, double strength)
        {
            if (c == null || strength < PlainWhiteSaturation)
            {
                return FormattableString.Invariant($"hue:{WarmHue:0} saturation:{PlainWhiteSaturation:0.00} kelvin:{WarmKelvin}");
            }
            return FormattableString.Invariant($"hue:{c.Value.GetHue():0} saturation:{strength:0.00} kelvin:{WarmKelvin}");
        }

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

            // Rank clusters as accents against the warm-white base: how much of the image they cover, times how far
            // their hue is from warm white. Warm browns and oranges disappear into the base anyway, so cooler hues
            // (a blue sky, say) come first even when they're muted. Grey clusters aren't accents at all.
            List<Tuple<Color, double>> accents = new List<Tuple<Color, double>>();

            foreach (var cluster in clusters.Where(s => s.Proportion > 0.038))
            {
                var color = Color.FromArgb(
                    (int)(cluster.Centroid[0] * 255),
                    (int)(cluster.Centroid[1] * 255),
                    (int)(cluster.Centroid[2] * 255)
                );

                // Near-black clusters can have a high saturation ratio from a couple of points of channel imbalance
                // (rgb(10,12,11) reads as 17% green), so a colour must also have visible chroma to count as a hue.
                if (HsvSaturation(color) < MinAccentSaturation || Chroma(color) < MinAccentChroma)
                {
                    continue;
                }

                accents.Add(Tuple.Create(color, cluster.Proportion * (WarmHueBias + HueContrastWithWarm(color))));
            }

            List<Color> topVibrantColors = accents.OrderByDescending(c => c.Item2).Take(8).Select(c => c.Item1).ToList();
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

            // Best accents first; empty when the art is entirely grey
            return topVibrantColors;
        }

        static double Chroma(Color c) => (Math.Max(c.R, Math.Max(c.G, c.B)) - Math.Min(c.R, Math.Min(c.G, c.B))) / 255.0;

        static double HsvSaturation(Color c)
        {
            double max = Math.Max(c.R, Math.Max(c.G, c.B)) / 255.0;
            double min = Math.Min(c.R, Math.Min(c.G, c.B)) / 255.0;
            return max == 0 ? 0 : (max - min) / max;
        }

        /// <summary>0 when the colour's hue matches warm white's amber, 1 when it's opposite (blue).</summary>
        static double HueContrastWithWarm(Color c)
        {
            double distance = Math.Abs(c.GetHue() - WarmHue) % 360;
            return Math.Min(distance, 360 - distance) / 180;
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
