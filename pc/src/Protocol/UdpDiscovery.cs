using System;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using PicoSpatialFileLink.Core;

namespace PicoSpatialFileLink.Protocol
{
    public sealed class UdpDiscovery : IDisposable
    {
        public event Action<string, int, string> PeerDiscovered;

        private readonly int _port;
        private UdpClient _udp;
        private Thread _thread;
        private volatile bool _running;

        public UdpDiscovery(int port)
        {
            _port = port;
        }

        public bool Start()
        {
            if (_running) return true;
            try
            {
                _udp = new UdpClient();
                _udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                _udp.Client.Bind(new IPEndPoint(IPAddress.Any, _port));
                _running = true;
                _thread = new Thread(ListenLoop);
                _thread.IsBackground = true;
                _thread.Name = "UdpDiscoveryListener";
                _thread.Start();
                return true;
            }
            catch
            {
                Stop();
                return false;
            }
        }

        public void Stop()
        {
            _running = false;
            try { if (_udp != null) _udp.Close(); } catch { }
            _udp = null;
        }

        private void ListenLoop()
        {
            while (_running)
            {
                try
                {
                    var remote = new IPEndPoint(IPAddress.Any, 0);
                    byte[] data = _udp.Receive(ref remote);
                    if (data == null || data.Length == 0 || data.Length > 8192) continue;

                    string remoteIp = remote.Address.ToString();
                    if (!NetworkHelper.IsLanIpv4(remoteIp)) continue;

                    string text = Encoding.UTF8.GetString(data);
                    var dict = SimpleJson.DeserializeDict(text);
                    string type = SimpleJson.GetString(dict, "type", "");
                    if (type != "pico-spatial-files-discover") continue;

                    bool foreground = SimpleJson.GetBool(dict, "foreground", true);
                    if (!foreground) continue;

                    int vrPort = SimpleJson.GetInt(dict, "vrPort", 19766);
                    string deviceName = SimpleJson.GetString(dict, "deviceName", "PICO 头显");
                    var handler = PeerDiscovered;
                    if (handler != null) handler(remoteIp, vrPort, deviceName);
                }
                catch (SocketException)
                {
                    if (!_running) break;
                    Thread.Sleep(200);
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch
                {
                    if (!_running) break;
                    Thread.Sleep(200);
                }
            }
        }

        public void Dispose()
        {
            Stop();
        }
    }
}
