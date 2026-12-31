using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using BepInEx;
using BepInEx.Logging;
using UnityEngine;
using UnityEngine.XR;

namespace IndexFingers
{
    [BepInPlugin("indexfingers.lcvr", "LCVR-IndexFingers", "1.0.0")]
    [BepInDependency("io.daxcess.lcvr")]
    public class Plugin : BaseUnityPlugin
    {
        static ManualLogSource log;
        static string folder;
        static UdpClient udp;
        static Process helper;
        static Component player;
        static float nextTry, nextReport, started;
        static bool reading, complained, repeated;
        const string Steps = "Hold each for 2 sec:\n1. Hands open\n2. Fists, thumbs ON a button\n3. Fists, thumbs OFF";
        // Poses are not saved before this time, so nothing replaces the instructions.
        internal static float calibrateAfter = float.MaxValue;
        static string status = "nothing received from helper";
        static readonly float[] curls = Enumerable.Repeat(-1f, 10).ToArray();
        static readonly Hand[] hands = { new Hand("L", "left", 0), new Hand("R", "right", 5) };

        void Awake()
        {
            log = Logger;
            log.LogInfo("IndexFingers 1.0.0 loaded");
            folder = Path.GetDirectoryName(Info.Location);
            // Static event: keeps running even if the game destroys the plugin object.
            // It runs after LCVR has posed the hands, so this mod has the last word.
            Application.onBeforeRender += Tick;
        }

        static void Tick()
        {
            try
            {
                if (!FindPlayer()) return;
                // Players without Index controllers only need to see other people's fingers.
                if (udp == null && (HasIndex(XRNode.LeftHand) || HasIndex(XRNode.RightHand))) StartHelper();
                if (udp == null) { Net.Update(player, hands); return; }
                Receive();

                if (!reading && hands.All(h => h.HasData(curls)))
                {
                    reading = true;
                    Notify(Steps);
                    calibrateAfter = Time.unscaledTime + 10f;
                }
                // The game fades tips quickly, so show the instructions a second time.
                if (reading && !repeated && Time.unscaledTime > calibrateAfter - 5f)
                {
                    repeated = true;
                    Notify(Steps);
                }
                if (!reading && !complained && Time.unscaledTime - started > 10f)
                {
                    complained = true;
                    Notify("Can't read fingers: " + status);
                }
                if (Time.unscaledTime >= nextReport)
                {
                    nextReport = Time.unscaledTime + 5f;
                    log.LogInfo($"status={status}; helper running={!helper.HasExited}; curls={string.Join(" ", curls.Select(c => c.ToString("0.00")))}; {hands[0].Describe()}; {hands[1].Describe()}");
                }

                foreach (var hand in hands) hand.Update(player.transform, curls, log);
                Net.Update(player, hands);
            }
            catch (Exception e)
            {
                log.LogError(e);
                Application.onBeforeRender -= Tick;
            }
        }

        static bool HasIndex(XRNode node)
        {
            var device = InputDevices.GetDeviceAtXRNode(node);
            return device.isValid && device.name.Contains("Index");
        }

        static void StartHelper()
        {
            udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            var port = ((IPEndPoint)udp.Client.LocalEndPoint).Port;
            var info = new ProcessStartInfo(Path.Combine(folder, "IndexFingersHelper.exe"), port + " " + Process.GetCurrentProcess().Id)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = folder
            };
            // Without this SteamVR would treat the helper as the game itself.
            foreach (var name in new[] { "SteamAppId", "SteamGameId", "SteamOverlayGameId" })
                info.EnvironmentVariables.Remove(name);
            helper = Process.Start(info);
            started = Time.unscaledTime;
        }

        static void Receive()
        {
            var from = new IPEndPoint(IPAddress.Loopback, 0);
            while (udp.Available > 0)
            {
                var parts = Encoding.UTF8.GetString(udp.Receive(ref from)).Split('|');
                status = parts[0];
                var values = parts[1].Split(',');
                for (var i = 0; i < 10; i++) curls[i] = float.Parse(values[i], CultureInfo.InvariantCulture);
            }
        }

        // Shows a pop-up on the in-game HUD, and writes the same text to the log.
        internal static void Notify(string text)
        {
            log.LogInfo(text);
            var type = Type.GetType("HUDManager, Assembly-CSharp");
            var hud = type?.GetProperty("Instance")?.GetValue(null) ?? type?.GetField("Instance")?.GetValue(null);
            if (hud != null) type.GetMethod("DisplayTip")?.Invoke(hud, new object[] { "IndexFingers", text, false, false, "LC_Tip1" });
        }

        static bool FindPlayer()
        {
            if (player != null) return true;
            if (Time.unscaledTime < nextTry) return false;
            var type = Type.GetType("GameNetworkManager, Assembly-CSharp");
            var manager = type?.GetProperty("Instance")?.GetValue(null) as Component;
            if (manager != null)
                player = type.GetField("localPlayerController")?.GetValue(manager) as Component;
            if (player == null) nextTry = Time.unscaledTime + 1f;
            return player != null;
        }
    }

    class Hand
    {
        readonly string side, name;
        readonly int offset;
        Transform[][] fingers;
        Quaternion[][] open, closed;
        readonly float[] curl = new float[5];
        float openTime, fistTime, upTime, upWeight, nextSearch;
        Quaternion[] up;
        string bones = "not searched yet";

        public Hand(string side, string name, int offset) { this.side = side; this.name = name; this.offset = offset; }

        public bool HasData(float[] curls) => curls[offset] >= 0;

        bool touching, touchSeen, posed;

        // The finger bones this mod is currently posing, or null.
        public Transform[][] Pose => posed ? fingers : null;

        public string Describe() => $"{name}: bones={bones}, open={open != null}, fist={closed != null}, thumbsUp={up != null}, thumbTouch={touching}, touchSeen={touchSeen}";

        // Is the thumb resting on a button, the stick or the trackpad?
        bool ThumbTouching()
        {
            var device = InputDevices.GetDeviceAtXRNode(side == "L" ? XRNode.LeftHand : XRNode.RightHand);
            bool On(InputFeatureUsage<bool> usage) => device.TryGetFeatureValue(usage, out var value) && value;
            var stickMoved = device.TryGetFeatureValue(CommonUsages.primary2DAxis, out var stick) && stick.magnitude > 0.15f;
            return stickMoved || On(CommonUsages.primaryTouch) || On(CommonUsages.secondaryTouch)
                || On(CommonUsages.primary2DAxisTouch) || On(CommonUsages.secondary2DAxisTouch);
        }

        public void Update(Transform player, float[] curls, ManualLogSource log)
        {
            if ((fingers == null || fingers[0][0] == null) && Time.unscaledTime >= nextSearch)
            {
                nextSearch = Time.unscaledTime + 2f;
                FindBones(player);
            }
            posed = false;
            if (fingers == null || fingers[0][0] == null || !HasData(curls)) return;
            touching = ThumbTouching();
            touchSeen |= touching;

            var raw = curls.Skip(offset).Take(5).ToArray();
            // Thumb: down when resting on something. Thumbs up only when it is free and
            // the middle, ring and little fingers are all down.
            var thumbsUp = !touching && raw.Skip(2).All(c => c > 0.6f);
            var target = (float[])raw.Clone();
            if (touching) target[0] = 1f;
            upWeight = Mathf.Lerp(upWeight, thumbsUp ? 1f : 0f, 1f - Mathf.Exp(-25f * Time.unscaledDeltaTime));
            for (var i = 0; i < 5; i++) curl[i] = Mathf.Lerp(curl[i], target[i], 1f - Mathf.Exp(-25f * Time.unscaledDeltaTime));

            // Learn what LCVR's open hand and fist look like, then blend each finger between them.
            if (open == null || closed == null || up == null)
            {
                if (Time.unscaledTime >= Plugin.calibrateAfter) Calibrate(raw, log);
                return;
            }

            for (var f = 0; f < 5; f++)
                for (var j = 0; j < fingers[f].Length; j++)
                    fingers[f][j].localRotation = Quaternion.Slerp(open[f][j], closed[f][j], curl[f]);
            for (var j = 0; j < fingers[0].Length; j++)
                fingers[0][j].localRotation = Quaternion.Slerp(fingers[0][j].localRotation, up[j], upWeight);
            posed = true;
        }

        // The thumb is ignored here: it rarely reads as fully open or closed.
        void Calibrate(float[] raw, ManualLogSource log)
        {
            openTime = open == null && !touching && raw.Skip(1).All(c => c < 0.3f) ? openTime + Time.unscaledDeltaTime : 0f;
            fistTime = closed == null && touching && raw.Skip(1).All(c => c > 0.7f) ? fistTime + Time.unscaledDeltaTime : 0f;
            upTime = up == null && closed != null && !touching && raw.Skip(1).All(c => c > 0.7f) ? upTime + Time.unscaledDeltaTime : 0f;
            if (upTime > 1f) { up = Snapshot()[0]; Plugin.Notify(name + " hand: thumbs up saved"); }
            if (up != null && closed != null && up.Zip(closed[0], Quaternion.Angle).Sum() < 15f)
            {
                Plugin.Notify(name + " hand: thumbs up looked like a fist. Lift your thumb higher.");
                up = null;
            }
            if (openTime > 1f) { open = Snapshot(); Plugin.Notify(name + " hand: open pose saved"); }
            if (fistTime > 1f) { closed = Snapshot(); Plugin.Notify(name + " hand: fist pose saved"); }

            // If both poses look the same, LCVR was not moving the hand yet. Try again.
            if (open != null && closed != null && Quaternion.Angle(open[2][0], closed[2][0]) < 10f)
            {
                Plugin.Notify(name + " hand: the game's fingers did not move. Try again.");
                open = closed = null;
                up = null;
            }
        }

        Quaternion[][] Snapshot() => fingers.Select(f => f.Select(b => b.localRotation).ToArray()).ToArray();

        void FindBones(Transform player)
        {
            fingers = null;
            open = closed = null;
            up = null;
            var all = player.GetComponentsInChildren<Transform>(true);
            var hand = all.FirstOrDefault(t => t.name == "hand." + side && Where(t).Contains("ScavengerModelArmsOnly"));
            if (hand == null)
            {
                bones = "no arm hand; found " + string.Join(", ", all.Where(t => t.name.StartsWith("hand")).Select(Where));
                return;
            }

            fingers = Fingers(hand, side);
            bones = fingers != null ? "ok" : "missing fingers; hand has " +
                string.Join(", ", hand.GetComponentsInChildren<Transform>(true).Select(t => t.name));
        }

        // finger1 is the thumb, finger5 the little finger. Each has child joints.
        public static Transform[][] Fingers(Transform hand, string side)
        {
            var children = hand.GetComponentsInChildren<Transform>(true);
            var found = new List<Transform[]>();
            for (var i = 1; i <= 5; i++)
            {
                var root = children.FirstOrDefault(t => t.name == "finger" + i + "." + side);
                if (root == null) return null;
                found.Add(root.GetComponentsInChildren<Transform>(true).Where(t => t.name.StartsWith("finger")).ToArray());
            }
            return found.ToArray();
        }

        public static string Where(Transform t) => t.parent == null ? t.name : Where(t.parent) + "/" + t.name;
    }
}
