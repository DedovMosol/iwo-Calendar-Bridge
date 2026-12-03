using System;
using System.IO;
using System.Text;

namespace IwoBridge.Outlook
{
    /// <summary>Ограниченный перенос JPEG/PNG из вложения CID в обычный RTF pict, без доступа к сети.</summary>
    internal static class OutlookRtfRaster
    {
        private static readonly byte[] PngSignature = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
        private static readonly byte[] Hex = Encoding.ASCII.GetBytes("0123456789abcdef");
        private const int MaxEncodedBytes = 8 * 1024 * 1024;
        private const int MaxPixels = 16 * 1024 * 1024;

        public static bool TryWrite(Stream target, byte[] data, int? displayWidth = null, int? displayHeight = null)
        {
            if (data.Length > MaxEncodedBytes || !TryDimensions(data, out string blip, out int width, out int height)
                || width <= 0 || height <= 0 || width > 8192 || height > 8192 || (long)width * height > MaxPixels)
            {
                return false;
            }

            int w = displayWidth ?? width, h = displayHeight ?? height;
            if (w <= 0 || h <= 0 || w > 8192 || h > 8192) { return false; }
            string header = FormattableString.Invariant($"{{\\pict\\{blip}\\picw{width}\\pich{height}\\picwgoal{w * 15}\\pichgoal{h * 15} ");
            WritePicture(target, header, data, offset: 0, data.Length);
            return true;
        }

        public static void WritePicture(Stream target, string header, byte[] data, int offset, int end)
        {
            byte[] prefix = Encoding.ASCII.GetBytes(header);
            target.Write(prefix, 0, prefix.Length);
            var buffer = new byte[8192];
            while (offset < end)
            {
                int count = Math.Min(buffer.Length / 2, end - offset);
                for (int i = 0; i < count; i++)
                {
                    byte value = data[offset + i];
                    buffer[i * 2] = Hex[value >> 4];
                    buffer[i * 2 + 1] = Hex[value & 15];
                }

                target.Write(buffer, 0, count * 2);
                offset += count;
                StaWorker.Touch();
            }

            target.WriteByte((byte)'}');
        }

        private static bool TryDimensions(byte[] data, out string blip, out int width, out int height)
        {
            blip = string.Empty;
            width = height = 0;
            if (data.Length >= 33 && data[11] == 13 && data[12] == 'I' && data[13] == 'H' && data[14] == 'D' && data[15] == 'R')
            {
                bool png = true;
                for (int i = 0; i < PngSignature.Length; i++) { png &= data[i] == PngSignature[i]; }
                if (png)
                {
                    blip = "pngblip";
                    width = BigEndian32(data, 16);
                    height = BigEndian32(data, 20);
                    return true;
                }
            }

            if (data.Length < 4 || data[0] != 0xFF || data[1] != 0xD8) { return false; }
            int cursor = 2;
            while (cursor < data.Length - 3 && data[cursor++] == 0xFF)
            {
                while (cursor < data.Length - 2 && data[cursor] == 0xFF) { cursor++; }
                int tag = data[cursor++];
                if (tag == 0xDA || tag == 0xD9 || cursor > data.Length - 2) { return false; }
                int size = BigEndian16(data, cursor);
                if (size < 2 || size > data.Length - cursor) { return false; }
                if (tag == 0xC0 || tag == 0xC1 || tag == 0xC2)
                {
                    if (size < 8) { return false; }
                    blip = "jpegblip";
                    height = BigEndian16(data, cursor + 3);
                    width = BigEndian16(data, cursor + 5);
                    return true;
                }

                cursor += size;
            }

            return false;
        }

        private static int BigEndian16(byte[] data, int index) => (data[index] << 8) | data[index + 1];
        private static int BigEndian32(byte[] data, int index) => (BigEndian16(data, index) << 16) | BigEndian16(data, index + 2);
    }
}
