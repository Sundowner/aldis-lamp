// DeckSim: stand in for the Stream Deck app, for the Aldis Lamp bridge.
//
// The bridge dials the app, so testing its deck-facing logic does not need the
// app: this tool listens on a port, lets the bridge connect and register, then
// plays a scripted session — keys appearing with settings, with a title of your
// own, with nothing in the settings at all — while printing every frame the
// bridge sends back. It is how the label-after-a-restart paths get checked
// without touching the physical deck, and without the game: no press is
// simulated, so no keystroke goes anywhere.
//
//   DeckSim.exe <port>            run the scripted session against a bridge
//                                 started with
//                                   -port <port> -pluginUUID com.sundowner.aldislamp
//                                   -registerEvent registerPlugin
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

internal static class DeckSim
{
    const string Uuid = "com.sundowner.aldislamp";
    const string Action = "com.sundowner.aldislamp.lamp";

    static TcpClient client;
    static NetworkStream stream;
    static System.Diagnostics.Stopwatch watch = System.Diagnostics.Stopwatch.StartNew();

    static int Main(string[] args)
    {
        if (args.Length < 1)
        {
            Console.WriteLine("usage: DeckSim <port>");
            return 2;
        }
        int port;
        if (!int.TryParse(args[0], out port)) { Console.WriteLine("port must be a number"); return 2; }

        TcpListener listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();
        Console.WriteLine("sim app listening on " + port + "; start the bridge against it");
        client = listener.AcceptTcpClient();
        listener.Stop();
        stream = client.GetStream();
        Console.WriteLine("bridge connected");

        if (!Handshake()) return 1;

        // 1. registration + ack
        string first = Read();
        Console.WriteLine("bridge says: " + first);
        Send("{\"event\":\"registerPlugin\",\"type\":\"success\"}");

        // 2. a phrase key appears. The words on it are the bridge's business:
        //    Stream Deck has no title of its own for these keys.
        Send("{\"event\":\"willAppear\",\"action\":\"" + Action + "\",\"context\":\"sim-phrase\"," +
             "\"device\":\"sim-device\",\"payload\":{\"settings\":" + PhraseSettings + ",\"states\":[0]}}");
        Drain(600, "willAppear: phrase (auto label expected at once)");

        // 3. the app repaints the key from its own record - which holds no
        //    title - a moment after willAppear, so the label has to arrive
        //    again afterwards, and keep arriving while the page settles.
        Drain(3000, "late look (label expected again)");
        Drain(3000, "late look, continued");

        // 4. a key whose owner typed their own title: that text wins over the
        //    automatic wording.
        Send("{\"event\":\"willAppear\",\"action\":\"" + Action + "\",\"context\":\"sim-own\"," +
             "\"device\":\"sim-device\",\"payload\":{\"settings\":" + OwnTitleSettings + ",\"states\":[0]}}");
        Drain(3000, "willAppear: title of your own");

        // 5. a lamp-on key: no phrase at all, so the label comes from the mode.
        Send("{\"event\":\"willAppear\",\"action\":\"" + Action + "\",\"context\":\"sim-on\"," +
             "\"device\":\"sim-device\",\"payload\":{\"settings\":{\"mode\":\"on\",\"lampKey\":\"l\"},\"states\":[0]}}");
        Drain(3000, "willAppear: lamp on");

        // 6. the app sometimes hands over EMPTY settings. Nothing is known
        //    about that key, so nothing must be written on it.
        Send("{\"event\":\"willAppear\",\"action\":\"" + Action + "\",\"context\":\"sim-empty\"," +
             "\"device\":\"sim-device\",\"payload\":{\"settings\":{},\"states\":[0]}}");
        Drain(1500, "willAppear with empty settings (nothing expected)");

        Console.WriteLine("-- session done; the bridge should now exit on its own");
        client.Close();
        return 0;
    }

    const string PhraseSettings = "{\"mode\":\"phrase\",\"text\":\"heave to\",\"wpm\":12," +
        "\"lampKey\":\"l\",\"Title\":\"\",\"wpmInTitle\":true,\"cooldownMs\":0}";

    const string OwnTitleSettings = "{\"mode\":\"phrase\",\"text\":\"manoeuvre\",\"wpm\":8," +
        "\"lampKey\":\"l\",\"Title\":\"MANEUVRE\",\"wpmInTitle\":true,\"cooldownMs\":0}";

    static void Pause(int ms) { System.Threading.Thread.Sleep(ms); }

    // Read whatever the bridge sends for a while, one labelled block per step.
    static void Drain(int ms, string label)
    {
        Console.WriteLine("== " + label);
        client.ReceiveTimeout = ms;
        for (int i = 0; i < 8; i++)
        {
            string frame = Read();
            if (frame == null) break;
            Console.WriteLine("   [" + watch.ElapsedMilliseconds + "ms] " + Shorten(frame));
        }
    }

    // A state plate is 10-20 KB of base64; print what it is, not all of it.
    static string Shorten(string frame)
    {
        int at = frame.IndexOf("\"image\":\"", StringComparison.Ordinal);
        if (at < 0) return frame.Length > 400 ? frame.Substring(0, 400) + " ..." : frame;
        int end = frame.IndexOf('"', at + 9);
        if (end < 0) end = frame.Length;
        int len = end - (at + 9);
        return frame.Substring(0, at) + "\"image\":\"<" + len + " chars of png data>\"" +
               (end + 1 < frame.Length ? frame.Substring(end + 1) : "");
    }

    static bool Handshake()
    {
        StreamReader reader = new StreamReader(stream, Encoding.ASCII);
        string status = reader.ReadLine();
        string key = null, line;
        while ((line = reader.ReadLine()) != null && line.Length > 0)
            if (line.StartsWith("Sec-WebSocket-Key:", StringComparison.OrdinalIgnoreCase))
                key = line.Substring(18).Trim();
        if (status == null || key == null)
        {
            Console.WriteLine("no upgrade request (got: " + status + ")");
            return false;
        }
        using (SHA1 sha1 = SHA1.Create())
        {
            byte[] hash = sha1.ComputeHash(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11"));
            string accept = Convert.ToBase64String(hash);
            string response = "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\n" +
                "Connection: Upgrade\r\nSec-WebSocket-Accept: " + accept + "\r\n\r\n";
            byte[] rb = Encoding.ASCII.GetBytes(response);
            stream.Write(rb, 0, rb.Length);
            stream.Flush();
        }
        Console.WriteLine("websocket up");
        return true;
    }

    // Server to client: frames are not masked.
    static void Send(string text)
    {
        byte[] payload = Encoding.UTF8.GetBytes(text);
        List<byte> frame = new List<byte>();
        frame.Add(0x81);
        if (payload.Length < 126) frame.Add((byte)payload.Length);
        else if (payload.Length <= 0xFFFF)
        {
            frame.Add(126);
            frame.Add((byte)(payload.Length >> 8));
            frame.Add((byte)(payload.Length & 0xFF));
        }
        else
        {
            frame.Add(127);
            for (int shift = 56; shift >= 0; shift -= 8) frame.Add((byte)(payload.Length >> shift));
        }
        frame.AddRange(payload);
        byte[] bytes = frame.ToArray();
        stream.Write(bytes, 0, bytes.Length);
        stream.Flush();
    }

    // Client to us: frames arrive masked.
    static string Read()
    {
        int b0;
        try { b0 = stream.ReadByte(); } catch { return null; }
        if (b0 < 0) return null;
        int b1 = stream.ReadByte();
        if (b1 < 0) return null;
        bool masked = (b1 & 0x80) != 0;
        long len = b1 & 0x7F;
        if (len == 126)
        {
            int hi = stream.ReadByte(), lo = stream.ReadByte();
            len = (hi << 8) | lo;
        }
        else if (len == 127)
        {
            len = 0;
            for (int i = 0; i < 8; i++) { int q = stream.ReadByte(); if (q < 0) return null; len = (len << 8) | q; }
        }
        byte[] mask = new byte[4];
        if (masked)
            for (int i = 0; i < 4; i++) { int m = stream.ReadByte(); if (m < 0) return null; mask[i] = (byte)m; }
        // Text frames are UTF-8, so collect the bytes and decode them: building
        // the string one byte at a time turns "≡" into three nonsense letters
        // and makes a correct label look broken.
        List<byte> raw = new List<byte>();
        for (long i = 0; i < len; i++)
        {
            int c = stream.ReadByte();
            if (c < 0) return null;
            raw.Add((byte)(masked ? (c ^ mask[i % 4]) : c));
        }
        return Encoding.UTF8.GetString(raw.ToArray());
    }
}
