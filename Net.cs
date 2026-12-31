using System;
using System.Collections.Generic;
using System.Linq;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;

namespace IndexFingers
{
    // Sends finger rotations to other players who have the mod. The host passes them on.
    static class Net
    {
        const string Message = "IndexFingers.Pose.1";

        class Remote
        {
            public Component Player;
            public Quaternion[][][] Target = new Quaternion[2][][], Current = new Quaternion[2][][];
            public Transform[][][] Bones = new Transform[2][][];
            public float Time;
        }

        static CustomMessagingManager registered;
        static readonly Dictionary<byte, Remote> remotes = new Dictionary<byte, Remote>();
        static float nextSend;

        public static void Update(Component player, Hand[] hands)
        {
            var net = NetworkManager.Singleton;
            var messages = net == null || !net.IsListening ? null : net.CustomMessagingManager;
            if (messages == null) { registered = null; remotes.Clear(); return; }
            if (messages != registered)
            {
                messages.RegisterNamedMessageHandler(Message, Receive);
                registered = messages;
                remotes.Clear();
            }

            if (Time.unscaledTime >= nextSend && hands.Any(h => h.Pose != null))
            {
                nextSend = Time.unscaledTime + 0.05f;
                var id = (byte)Convert.ToUInt64(player.GetType().GetField("playerClientId").GetValue(player));
                var data = Pack(id, hands);
                if (net.IsServer) Relay(data, NetworkManager.ServerClientId);
                else Send(data, NetworkManager.ServerClientId);
            }

            Apply();
        }

        static byte[] Pack(byte id, Hand[] hands)
        {
            var bytes = new List<byte> { id };
            foreach (var hand in hands)
            {
                var pose = hand.Pose;
                bytes.Add((byte)(pose == null ? 0 : 1));
                if (pose == null) continue;
                foreach (var finger in pose)
                {
                    bytes.Add((byte)finger.Length);
                    foreach (var bone in finger)
                    {
                        var q = bone.localRotation;
                        foreach (var v in new[] { q.x, q.y, q.z, q.w })
                            bytes.AddRange(BitConverter.GetBytes((short)Mathf.RoundToInt(v * 32767f)));
                    }
                }
            }
            return bytes.ToArray();
        }

        static void Send(byte[] data, ulong client)
        {
            using (var writer = new FastBufferWriter(data.Length + 8, Allocator.Temp))
            {
                writer.WriteValueSafe((ushort)data.Length);
                writer.WriteBytesSafe(data);
                registered.SendNamedMessage(Message, client, writer, NetworkDelivery.UnreliableSequenced);
            }
        }

        static void Relay(byte[] data, ulong sender)
        {
            var net = NetworkManager.Singleton;
            foreach (var client in net.ConnectedClientsIds)
                if (client != sender && client != net.LocalClientId) Send(data, client);
        }

        static void Receive(ulong sender, FastBufferReader reader)
        {
            reader.ReadValueSafe(out ushort length);
            var data = new byte[length];
            reader.ReadBytesSafe(ref data, length);
            if (NetworkManager.Singleton.IsServer) Relay(data, sender);

            var at = 0;
            var id = data[at++];
            if (!remotes.TryGetValue(id, out var remote)) remotes[id] = remote = new Remote();
            remote.Time = Time.unscaledTime;
            for (var h = 0; h < 2; h++)
            {
                if (data[at++] == 0) { remote.Target[h] = null; continue; }
                var pose = new Quaternion[5][];
                for (var f = 0; f < 5; f++)
                {
                    pose[f] = new Quaternion[data[at++]];
                    for (var j = 0; j < pose[f].Length; j++, at += 8)
                        pose[f][j] = new Quaternion(Read(data, at), Read(data, at + 2), Read(data, at + 4), Read(data, at + 6)).normalized;
                }
                remote.Target[h] = pose;
            }
        }

        static float Read(byte[] data, int at) => BitConverter.ToInt16(data, at) / 32767f;

        static void Apply()
        {
            foreach (var entry in remotes)
            {
                var remote = entry.Value;
                if (Time.unscaledTime - remote.Time > 0.5f) continue;
                if (remote.Player == null)
                {
                    var type = Type.GetType("StartOfRound, Assembly-CSharp");
                    var round = type?.GetProperty("Instance")?.GetValue(null);
                    var players = type?.GetField("allPlayerScripts")?.GetValue(round) as Component[];
                    if (players == null || entry.Key >= players.Length) continue;
                    remote.Player = players[entry.Key];
                }
                for (var h = 0; h < 2; h++)
                {
                    var target = remote.Target[h];
                    if (target == null) continue;
                    if (remote.Bones[h] == null || remote.Bones[h][0][0] == null)
                    {
                        var side = h == 0 ? "L" : "R";
                        // The full body model, which is what other players see.
                        var hand = remote.Player.GetComponentsInChildren<Transform>(true).FirstOrDefault(t =>
                            t.name == "hand." + side && Hand.Where(t).Contains("ScavengerModel/") && !Hand.Where(t).Contains("ArmsOnly"));
                        remote.Bones[h] = hand == null ? null : Hand.Fingers(hand, side);
                        if (remote.Bones[h] == null) continue;
                        remote.Current[h] = null;
                    }
                    var current = remote.Current[h] ?? (remote.Current[h] = target.Select(f => (Quaternion[])f.Clone()).ToArray());
                    for (var f = 0; f < 5; f++)
                        for (var j = 0; j < Math.Min(current[f].Length, remote.Bones[h][f].Length); j++)
                        {
                            current[f][j] = Quaternion.Slerp(current[f][j], target[f][j], 1f - Mathf.Exp(-25f * Time.unscaledDeltaTime));
                            remote.Bones[h][f][j].localRotation = current[f][j];
                        }
                }
            }
        }
    }
}
