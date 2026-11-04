using System;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace dtaq_player
{
    internal sealed class UdpTransport : IDisposable
    {
        private readonly int _port;
        private readonly UdpClient _sender;
        private UdpClient _receiver;
        private readonly SemaphoreSlim _sendGate = new SemaphoreSlim(1, 1);
        private readonly UTF8Encoding _utf8 = new UTF8Encoding(false, true);
        private readonly int _sourcePort;
        private volatile bool _stopped;
        public event Action<string> MessageReceived;

        public UdpTransport(int port)
        {
            _port = port;
            // A configured destination can itself be in the ephemeral range.
            // Never reserve that destination as this instance's source port.
            do
            {
                _sender = new UdpClient(AddressFamily.InterNetwork);
                try
                {
                    _sender.Client.ExclusiveAddressUse = true;
                    _sender.Client.Bind(new IPEndPoint(IPAddress.Any, 0));
                    _sourcePort = ((IPEndPoint)_sender.Client.LocalEndPoint).Port;
                }
                catch { _sender.Close(); throw; }
                if (_sourcePort == port) _sender.Close();
            } while (_sourcePort == port);
            _sender.EnableBroadcast = true;
        }

        public void StartReceiving()
        {
            var receiver = new UdpClient(AddressFamily.InterNetwork);
            try
            {
                receiver.ExclusiveAddressUse = true;
                receiver.Client.Bind(new IPEndPoint(IPAddress.Any, _port));
            }
            catch (SocketException error)
            {
                receiver.Close();
                throw new IOException("UDP " + _port + " 포트를 열 수 없습니다. 같은 PC의 다른 수신 프로그램이 사용 중인지 확인하세요.", error);
            }
            _receiver = receiver;
            ReceiveAsync();
        }

        public async Task SendAsync(string text)
        {
            byte[] bytes = _utf8.GetBytes(text);
            if (bytes.Length > 65507) throw new ArgumentException("UDP 메시지는 UTF-8 기준 65,507바이트 이하여야 합니다.");
            await _sendGate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_stopped) throw new ObjectDisposedException("UdpTransport");
                // Limited IPv4 broadcast is sent once, avoiding duplicate packets
                // from sending on multiple NICs. With no LAN, allow local tests.
                IPAddress destination = HasLanInterface() ? IPAddress.Broadcast : IPAddress.Loopback;
                await _sender.SendAsync(bytes, bytes.Length, new IPEndPoint(destination, _port)).ConfigureAwait(false);
            }
            finally { _sendGate.Release(); }
        }

        private async void ReceiveAsync()
        {
            while (!_stopped)
            {
                try
                {
                    UdpReceiveResult packet = await _receiver.ReceiveAsync().ConfigureAwait(false);
                    // Source ports are per process; filtering by IP alone would
                    // incorrectly discard another player on the same computer.
                    if (packet.RemoteEndPoint.Port == _sourcePort && IsLocalAddress(packet.RemoteEndPoint.Address)) continue;
                    string text = _utf8.GetString(packet.Buffer);
                    var handler = MessageReceived;
                    if (!_stopped && handler != null) handler(text);
                }
                catch (ObjectDisposedException) { break; }
                catch (SocketException error)
                {
                    if (_stopped) break;
                    PlayerLog.Write("UDP 수신 오류", error);
                    await Task.Delay(100).ConfigureAwait(false);
                }
                catch (DecoderFallbackException error) { PlayerLog.Write("UTF-8이 아닌 UDP 메시지를 무시했습니다.", error); }
                catch (Exception error)
                {
                    if (_stopped) break;
                    PlayerLog.Write("UDP 메시지 처리 오류", error);
                }
            }
        }

        private static bool HasLanInterface()
        {
            foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
                if (nic.OperationalStatus == OperationalStatus.Up && nic.NetworkInterfaceType != NetworkInterfaceType.Loopback
                    && nic.NetworkInterfaceType != NetworkInterfaceType.Tunnel)
                    foreach (UnicastIPAddressInformation address in nic.GetIPProperties().UnicastAddresses)
                        if (address.Address.AddressFamily == AddressFamily.InterNetwork) return true;
            return false;
        }

        private static bool IsLocalAddress(IPAddress source)
        {
            if (IPAddress.IsLoopback(source)) return true;
            foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
                foreach (UnicastIPAddressInformation address in nic.GetIPProperties().UnicastAddresses)
                    if (address.Address.Equals(source)) return true;
            return false;
        }

        public void Dispose()
        {
            _stopped = true;
            if (_receiver != null) _receiver.Close();
            _sender.Close();
        }
    }
}
