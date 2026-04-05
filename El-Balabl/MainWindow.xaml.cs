using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;

namespace El_Balabl
{
    public partial class MainWindow : Window
    {
        private const string AllPeerId = "all";
        private const string AppProtocolId = "el-balabl-chat-v1";
        private const int NetworkPort = 38123;
        private const string SharedSecret = "ElBalabl-Local-Chat-Shared-Key-v1";
        private static readonly byte[] EncryptionKey = SHA256.HashData(Encoding.UTF8.GetBytes(SharedSecret));

        private readonly ObservableCollection<string> _messages = [];
        private readonly ObservableCollection<PeerInfo> _peers = [];
        private readonly Dictionary<string, PeerInfo> _peersById = [];

        private readonly DispatcherTimer _cleanupTimer;

        private UdpClient? _udpClient;
        private CancellationTokenSource? _cts;

        private string _userId = string.Empty;
        private string _userName = string.Empty;

        private string ProfilePath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "El-Balabl",
            "profile.json");

        public MainWindow()
        {
            InitializeComponent();

            MessagesListBox.ItemsSource = _messages;
            PeersListBox.ItemsSource = _peers;
            EnsureAllPeer();
            PeersListBox.SelectedIndex = 0;

            _cleanupTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(10)
            };
            _cleanupTimer.Tick += (_, _) => RemoveInactivePeers();

            Loaded += MainWindow_Loaded;
            Closing += MainWindow_Closing;
        }

        private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
        {
            var profile = await TryLoadProfileAsync();
            if (profile is null)
            {
                SetupOverlay.Visibility = Visibility.Visible;
                NameTextBox.Focus();
                return;
            }

            ApplyProfile(profile);
            await StartNetworkAsync();
        }

        private async void SaveNameButton_Click(object sender, RoutedEventArgs e)
        {
            var userName = NameTextBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(userName))
            {
                MessageBox.Show("Please enter a valid name.", "Notice", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var profile = new UserProfile
            {
                UserId = Guid.NewGuid().ToString("N"),
                UserName = userName
            };

            await SaveProfileAsync(profile);
            ApplyProfile(profile);
            SetupOverlay.Visibility = Visibility.Collapsed;
            await StartNetworkAsync();
        }

        private void ApplyProfile(UserProfile profile)
        {
            _userId = profile.UserId;
            _userName = profile.UserName;
            UserHeaderText.Text = $"User: {_userName}";
        }

        private async Task StartNetworkAsync()
        {
            if (_udpClient is not null)
            {
                return;
            }

            _cts = new CancellationTokenSource();

            _udpClient = new UdpClient(AddressFamily.InterNetwork);
            _udpClient.ExclusiveAddressUse = false;
            _udpClient.EnableBroadcast = false;
            _udpClient.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            _udpClient.Client.Bind(new IPEndPoint(IPAddress.Any, NetworkPort));

            StatusText.Text = "Connected (stealth mode: no discovery/broadcast)";
            _cleanupTimer.Start();

            _ = Task.Run(() => ListenLoopAsync(_cts.Token));
            await Task.CompletedTask;
        }

        private async Task ListenLoopAsync(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                UdpReceiveResult received;

                try
                {
                    if (_udpClient is null)
                    {
                        return;
                    }

                    received = await _udpClient.ReceiveAsync(token);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch
                {
                    continue;
                }

                NetworkPacket? packet;
                try
                {
                    packet = DecryptPacket(received.Buffer);
                }
                catch
                {
                    continue;
                }

                if (packet is null || packet.AppId != AppProtocolId || packet.SenderId == _userId)
                {
                    continue;
                }

                await Dispatcher.InvokeAsync(() => HandlePacket(packet, received.RemoteEndPoint));
            }
        }

        private void HandlePacket(NetworkPacket packet, IPEndPoint remoteEndPoint)
        {
            UpdatePeer(packet.SenderId, packet.SenderName, remoteEndPoint.Address);

            switch (packet.Type)
            {
                case "public" when !string.IsNullOrWhiteSpace(packet.Message):
                    AddMessage($"[All] {packet.SenderName}: {packet.Message}");
                    break;

                case "private" when packet.TargetId == _userId && !string.IsNullOrWhiteSpace(packet.Message):
                    AddMessage($"[Private] {packet.SenderName}: {packet.Message}");
                    break;
            }
        }

        private void UpdatePeer(string peerId, string peerName, IPAddress ip)
        {
            if (_peersById.TryGetValue(peerId, out var existing))
            {
                existing.Name = peerName;
                existing.Address = ip.ToString();
                existing.LastSeenUtc = DateTime.UtcNow;
                PeersListBox.Items.Refresh();
                return;
            }

            var peer = new PeerInfo
            {
                Id = peerId,
                Name = peerName,
                Address = ip.ToString(),
                LastSeenUtc = DateTime.UtcNow
            };

            _peersById[peerId] = peer;
            _peers.Add(peer);
        }

        private void EnsureAllPeer()
        {
            if (_peersById.ContainsKey(AllPeerId))
            {
                return;
            }

            var all = new PeerInfo
            {
                Id = AllPeerId,
                Name = "All",
                Address = string.Empty,
                LastSeenUtc = DateTime.MaxValue
            };

            _peersById[AllPeerId] = all;
            _peers.Insert(0, all);
        }

        private void RemoveInactivePeers()
        {
            var cutoff = DateTime.UtcNow.AddMinutes(-3);
            var stale = _peers.Where(p => p.LastSeenUtc < cutoff).ToList();
            foreach (var peer in stale)
            {
                if (peer.Id == AllPeerId)
                {
                    continue;
                }

                _peersById.Remove(peer.Id);
                _peers.Remove(peer);
            }
        }

        private void SendAllButton_Click(object sender, RoutedEventArgs e)
        {
            var text = MessageTextBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(text))
            {
                return;
            }

            var targets = _peers.Where(p => p.Id != AllPeerId).ToList();
            if (targets.Count == 0)
            {
                MessageBox.Show("No online users to send.", "Info", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            foreach (var peer in targets)
            {
                if (!IPAddress.TryParse(peer.Address, out var ip))
                {
                    continue;
                }

                var packet = CreatePacket("public", text, peer.Id);
                SendPacket(packet, new IPEndPoint(ip, NetworkPort));
            }

            AddMessage($"[Me -> All] {text}");
            MessageTextBox.Clear();
        }

        private void SendPrivateButton_Click(object sender, RoutedEventArgs e)
        {
            var text = MessageTextBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(text))
            {
                return;
            }

            if (PeersListBox.SelectedItem is not PeerInfo peer)
            {
                MessageBox.Show("Select a user first.", "Notice", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            if (peer.Id == AllPeerId)
            {
                SendAllButton_Click(sender, e);
                return;
            }

            if (!IPAddress.TryParse(peer.Address, out var ip))
            {
                return;
            }

            var packet = CreatePacket("private", text, peer.Id);
            SendPacket(packet, new IPEndPoint(ip, NetworkPort));

            AddMessage($"[Me -> {peer.Name}] {text}");
            MessageTextBox.Clear();
        }

        private void MessageTextBox_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                if (PeersListBox.SelectedItem is PeerInfo peer && peer.Id == AllPeerId)
                {
                    SendAllButton_Click(sender, new RoutedEventArgs());
                }
                else
                {
                    SendPrivateButton_Click(sender, new RoutedEventArgs());
                }
            }
        }

        private NetworkPacket CreatePacket(string type, string? message, string? targetId)
        {
            return new NetworkPacket
            {
                AppId = AppProtocolId,
                Type = type,
                SenderId = _userId,
                SenderName = _userName,
                TargetId = targetId,
                Message = message,
                SentAt = DateTimeOffset.UtcNow
            };
        }

        private void SendPacket(NetworkPacket packet, IPEndPoint endPoint)
        {
            if (_udpClient is null)
            {
                return;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    var data = EncryptPacket(packet);
                    await _udpClient.SendAsync(data, endPoint);
                }
                catch
                {
                }
            });
        }

        private static byte[] EncryptPacket(NetworkPacket packet)
        {
            var plain = JsonSerializer.SerializeToUtf8Bytes(packet);
            var nonce = RandomNumberGenerator.GetBytes(12);
            var cipher = new byte[plain.Length];
            var tag = new byte[16];

            using var aes = new AesGcm(EncryptionKey);
            aes.Encrypt(nonce, plain, cipher, tag);

            var envelope = new EncryptedEnvelope
            {
                AppId = AppProtocolId,
                Nonce = Convert.ToBase64String(nonce),
                Cipher = Convert.ToBase64String(cipher),
                Tag = Convert.ToBase64String(tag)
            };

            return JsonSerializer.SerializeToUtf8Bytes(envelope);
        }

        private static NetworkPacket? DecryptPacket(byte[] payload)
        {
            var envelope = JsonSerializer.Deserialize<EncryptedEnvelope>(payload);
            if (envelope is null || envelope.AppId != AppProtocolId)
            {
                return null;
            }

            var nonce = Convert.FromBase64String(envelope.Nonce);
            var cipher = Convert.FromBase64String(envelope.Cipher);
            var tag = Convert.FromBase64String(envelope.Tag);
            var plain = new byte[cipher.Length];

            using var aes = new AesGcm(EncryptionKey);
            aes.Decrypt(nonce, cipher, tag, plain);

            return JsonSerializer.Deserialize<NetworkPacket>(plain);
        }

        private void AddMessage(string message)
        {
            _messages.Add(message);
            MessagesListBox.ScrollIntoView(message);
        }

        private async Task<UserProfile?> TryLoadProfileAsync()
        {
            if (!File.Exists(ProfilePath))
            {
                return null;
            }

            try
            {
                await using var stream = File.OpenRead(ProfilePath);
                var profile = await JsonSerializer.DeserializeAsync<UserProfile>(stream);
                if (profile is null || string.IsNullOrWhiteSpace(profile.UserId) || string.IsNullOrWhiteSpace(profile.UserName))
                {
                    return null;
                }

                return profile;
            }
            catch
            {
                return null;
            }
        }

        private async Task SaveProfileAsync(UserProfile profile)
        {
            var folder = Path.GetDirectoryName(ProfilePath);
            if (!string.IsNullOrWhiteSpace(folder))
            {
                Directory.CreateDirectory(folder);
            }

            await using var stream = File.Create(ProfilePath);
            await JsonSerializer.SerializeAsync(stream, profile);
        }

        private void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
        {
            _cleanupTimer.Stop();

            _cts?.Cancel();
            _udpClient?.Dispose();
            _cts?.Dispose();
        }

        private sealed class UserProfile
        {
            public string UserId { get; set; } = string.Empty;
            public string UserName { get; set; } = string.Empty;
        }

        private sealed class PeerInfo
        {
            public string Id { get; set; } = string.Empty;
            public string Name { get; set; } = string.Empty;
            public string Address { get; set; } = string.Empty;
            public DateTime LastSeenUtc { get; set; }

            public override string ToString() => Name;
        }

        private sealed class EncryptedEnvelope
        {
            public string AppId { get; set; } = string.Empty;
            public string Nonce { get; set; } = string.Empty;
            public string Cipher { get; set; } = string.Empty;
            public string Tag { get; set; } = string.Empty;
        }

        private sealed class NetworkPacket
        {
            public string AppId { get; set; } = string.Empty;
            public string Type { get; set; } = string.Empty;
            public string SenderId { get; set; } = string.Empty;
            public string SenderName { get; set; } = string.Empty;
            public string? TargetId { get; set; }
            public string? Message { get; set; }
            public DateTimeOffset SentAt { get; set; }
        }
    }
}