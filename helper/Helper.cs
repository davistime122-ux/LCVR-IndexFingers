using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Valve.VR;

// Reads finger curls from SteamVR in its own process and sends them to the mod.
// Message: "status|10 numbers" (left thumb..pinky, then right). -1 means no data.
class Helper
{
    static void Main(string[] args)
    {
        var udp = new UdpClient();
        udp.Connect("127.0.0.1", int.Parse(args[0]));
        var game = Process.GetProcessById(int.Parse(args[1]));
        var curls = new float[10];
        for (var i = 0; i < 10; i++) curls[i] = -1;

        void Send(string status)
        {
            var text = status + "|" + string.Join(",", Array.ConvertAll(curls, c => c.ToString(CultureInfo.InvariantCulture)));
            var bytes = Encoding.UTF8.GetBytes(text);
            udp.Send(bytes, bytes.Length);
        }

        try
        {
            var init = EVRInitError.None;
            OpenVR.Init(ref init, EVRApplicationType.VRApplication_Background);
            if (init != EVRInitError.None) { Send("SteamVR: " + init); return; }

            ulong set = 0;
            var actions = new ulong[2];
            var folder = AppDomain.CurrentDomain.BaseDirectory;
            var error = OpenVR.Input.SetActionManifestPath(Path.Combine(folder, "actions.json"));
            if (error == EVRInputError.None) error = OpenVR.Input.GetActionSetHandle("/actions/fingers", ref set);
            if (error == EVRInputError.None) error = OpenVR.Input.GetActionHandle("/actions/fingers/in/lefthand", ref actions[0]);
            if (error == EVRInputError.None) error = OpenVR.Input.GetActionHandle("/actions/fingers/in/righthand", ref actions[1]);
            if (error != EVRInputError.None) { Send("Setup: " + error); return; }

            // The high priority lets this read the controllers while the game has focus.
            var active = new[] { new VRActiveActionSet_t { ulActionSet = set, nPriority = 0x01000000 } };
            while (!game.HasExited)
            {
                var status = OpenVR.Input.UpdateActionState(active, (uint)Marshal.SizeOf(typeof(VRActiveActionSet_t))).ToString();
                for (var hand = 0; hand < 2; hand++)
                {
                    var data = new VRSkeletalSummaryData_t();
                    var result = OpenVR.Input.GetSkeletalSummaryData(actions[hand], EVRSummaryType.FromDevice, ref data);
                    var ok = result == EVRInputError.None;
                    if (!ok) status = result.ToString();
                    float[] raw = { data.flFingerCurl0, data.flFingerCurl1, data.flFingerCurl2, data.flFingerCurl3, data.flFingerCurl4 };
                    for (var i = 0; i < 5; i++) curls[hand * 5 + i] = ok ? raw[i] : -1;
                }
                Send(status);
                Thread.Sleep(11);
            }
        }
        catch (Exception e) { Send(e.GetType().Name + ": " + e.Message); }
    }
}
