using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace TABMP.NetNext.Transport
{
    public sealed class HandshakeResult
    {
        public bool Ok;
        public string Error;
        public string StatusText;
    }

    /// <summary>
    /// Challenge-response on the game password, unchanged in spirit from the old Secure.cs: the password is
    /// never sent, the host proves it knows it too, and both sides get a shared session key for optional
    /// frame encryption. Fixed-length fields, bounded reads, constant-time compare.
    /// </summary>
    public static class Handshake
    {
        private static readonly byte[] Magic = Encoding.ASCII.GetBytes("TABMP-NET2");
        private static readonly byte[] StatusMagic = Encoding.ASCII.GetBytes("TABMP-STAT");
        private const int ChallengeBytes = 16;
        private const int MacBytes = 32;
        private const int HandshakeTimeoutMs = 8000;

        public static byte[] DeriveKey(string password)
        {
            using (SHA256 sha = SHA256.Create())
            {
                return sha.ComputeHash(Encoding.UTF8.GetBytes("TABMP game key|" + (password ?? "")));
            }
        }

        public static byte[] ComputeMac(string password, string tag, byte[] a, byte[] b)
        {
            using (HMACSHA256 hmac = new HMACSHA256(DeriveKey(password)))
            {
                byte[] data = new byte[1 + a.Length + b.Length];
                data[0] = (byte)tag[0];
                Buffer.BlockCopy(a, 0, data, 1, a.Length);
                Buffer.BlockCopy(b, 0, data, 1 + a.Length, b.Length);
                return hmac.ComputeHash(data);
            }
        }

        private static bool Same(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length)
            {
                return false;
            }
            int diff = 0;
            for (int i = 0; i < a.Length; i++)
            {
                diff |= a[i] ^ b[i];
            }
            return diff == 0;
        }

        private static byte[] RandomBytes(int n)
        {
            byte[] data = new byte[n];
            using (RandomNumberGenerator rng = RandomNumberGenerator.Create())
            {
                rng.GetBytes(data);
            }
            return data;
        }

        private static byte[] ReadExactly(Stream s, int n)
        {
            byte[] data = new byte[n];
            int got = 0;
            while (got < n)
            {
                int r = s.Read(data, got, n - got);
                if (r <= 0)
                {
                    throw new EndOfStreamException();
                }
                got += r;
            }
            return data;
        }

        /// <summary>Host side. On success the stream is positioned at the first frame.</summary>
        public static HandshakeResult Server(Stream stream, string password, string statusText)
        {
            HandshakeResult result = new HandshakeResult();
            try
            {
                byte[] challenge = RandomBytes(ChallengeBytes);
                byte[] greeting = new byte[Magic.Length + ChallengeBytes + 1];
                Buffer.BlockCopy(Magic, 0, greeting, 0, Magic.Length);
                Buffer.BlockCopy(challenge, 0, greeting, Magic.Length, ChallengeBytes);
                greeting[greeting.Length - 1] = string.IsNullOrEmpty(password) ? (byte)0 : (byte)1;
                stream.Write(greeting, 0, greeting.Length);
                stream.Flush();

                byte[] first = ReadExactly(stream, Magic.Length);
                if (Same(first, StatusMagic))
                {
                    byte[] text = Encoding.UTF8.GetBytes(statusText ?? "");
                    byte[] len = new byte[4];
                    len[0] = (byte)text.Length;
                    len[1] = (byte)(text.Length >> 8);
                    len[2] = (byte)(text.Length >> 16);
                    len[3] = (byte)(text.Length >> 24);
                    stream.Write(len, 0, 4);
                    stream.Write(text, 0, text.Length);
                    stream.Flush();
                    result.Ok = false;
                    result.StatusText = statusText;
                    result.Error = "status";
                    return result;
                }
                if (!Same(first, Magic))
                {
                    result.Error = "wrong greeting";
                    return result;
                }
                byte[] clientChallenge = ReadExactly(stream, ChallengeBytes);
                byte[] mac = ReadExactly(stream, MacBytes);
                byte[] expected = ComputeMac(password, "C", challenge, clientChallenge);
                if (!Same(mac, expected))
                {
                    stream.WriteByte(1);
                    stream.Flush();
                    result.Error = "wrong game password";
                    return result;
                }
                byte[] reply = new byte[1 + MacBytes];
                reply[0] = 0;
                Buffer.BlockCopy(ComputeMac(password, "S", clientChallenge, challenge), 0, reply, 1, MacBytes);
                stream.Write(reply, 0, reply.Length);
                stream.Flush();
                result.Ok = true;
                return result;
            }
            catch (Exception ex)
            {
                result.Error = "handshake failed: " + ex.Message;
                return result;
            }
        }

        /// <summary>Joiner side. On success the stream is positioned at the first frame.</summary>
        public static HandshakeResult Client(Stream stream, string password)
        {
            HandshakeResult result = new HandshakeResult();
            try
            {
                byte[] magic = ReadExactly(stream, Magic.Length);
                if (!Same(magic, Magic))
                {
                    result.Error = "not a TABMP host (wrong greeting)";
                    return result;
                }
                byte[] serverChallenge = ReadExactly(stream, ChallengeBytes);
                byte[] flag = ReadExactly(stream, 1);
                byte[] clientChallenge = RandomBytes(ChallengeBytes);
                byte[] mac = ComputeMac(password, "C", serverChallenge, clientChallenge);
                byte[] answer = new byte[Magic.Length + ChallengeBytes + MacBytes];
                Buffer.BlockCopy(Magic, 0, answer, 0, Magic.Length);
                Buffer.BlockCopy(clientChallenge, 0, answer, Magic.Length, ChallengeBytes);
                Buffer.BlockCopy(mac, 0, answer, Magic.Length + ChallengeBytes, MacBytes);
                stream.Write(answer, 0, answer.Length);
                stream.Flush();

                byte[] status = ReadExactly(stream, 1);
                if (status[0] == 1)
                {
                    result.Error = "wrong game password";
                    return result;
                }
                if (status[0] == 2)
                {
                    result.Error = "the game is full";
                    return result;
                }
                byte[] serverMac = ReadExactly(stream, MacBytes);
                if (!Same(serverMac, ComputeMac(password, "S", clientChallenge, serverChallenge)))
                {
                    result.Error = "the host failed to prove the password";
                    return result;
                }
                result.Ok = true;
                return result;
            }
            catch (Exception ex)
            {
                result.Error = "handshake failed: " + ex.Message;
                return result;
            }
        }

        public static int TimeoutMs
        {
            get { return HandshakeTimeoutMs; }
        }
    }
}
