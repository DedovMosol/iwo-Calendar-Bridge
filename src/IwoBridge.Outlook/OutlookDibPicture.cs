using System;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

namespace IwoBridge.Outlook
{
    /// <summary>Outlook экспортирует статическое встроенное изображение как OLE-хранилище с BMP в CONTENTS.</summary>
    internal sealed class OutlookDibPicture
    {
        private const int MaxBitmapBytes = 8 * 1024 * 1024;
        private const int BitmapFileHeader = 14;
        private const int BitmapInfoHeader = 40;
        private const int ShareDenyWrite = 0x20;
        private const int ShareExclusive = 0x10;
        private static readonly Guid StaticDib = new Guid("00000316-0000-0000-C000-000000000046");
        private static readonly byte[] StorageSignature = { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1 };

        private readonly byte[] _bitmap;
        private readonly int _size;
        private readonly int _width;
        private readonly int _height;
        private readonly int _bits;
        private readonly int _stride;

        private OutlookDibPicture(byte[] bitmap, int size, int width, int height, int bits, int stride)
        {
            _bitmap = bitmap;
            _size = size;
            _width = width;
            _height = height;
            _bits = bits;
            _stride = stride;
        }

        internal static bool LooksLikeStorage(byte[] value)
        {
            if (value.Length < StorageSignature.Length) { return false; }
            for (int i = 0; i < StorageSignature.Length; i++)
            {
                if (value[i] != StorageSignature[i]) { return false; }
            }

            return true;
        }

        public static OutlookDibPicture? TryRead(byte[] value, string directory, int index)
        {
            if (value.Length > MaxBitmapBytes * 2 || !LooksLikeStorage(value)) { return null; }

            Directory.CreateDirectory(directory);
            string path = Path.Combine(directory, "picture-" + index.ToString(CultureInfo.InvariantCulture) + ".ole");
            using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.Write(value, 0, value.Length);
            }

            IStorage? storage = null;
            IStream? stream = null;
            try
            {
                // Читаем только пассивный поток; не загружаем, не активируем и не создаём OLE-объект.
                if (StgOpenStorage(path, IntPtr.Zero, ShareDenyWrite, IntPtr.Zero, 0, out storage) < 0
                    || storage is null || ReadClassStg(storage, out Guid clsid) < 0 || clsid != StaticDib
                    || storage.OpenStream("CONTENTS", IntPtr.Zero, ShareExclusive, 0, out stream) < 0 || stream is null)
                {
                    return null;
                }

                stream.Stat(out System.Runtime.InteropServices.ComTypes.STATSTG stat, 1);
                if (stat.cbSize < BitmapFileHeader + BitmapInfoHeader || stat.cbSize > MaxBitmapBytes)
                {
                    return null;
                }

                var bytes = new byte[(int)stat.cbSize];
                IntPtr read = Marshal.AllocHGlobal(sizeof(int));
                try
                {
                    Marshal.WriteInt32(read, 0);
                    stream.Read(bytes, bytes.Length, read);
                    return Marshal.ReadInt32(read) == bytes.Length ? ParseBitmap(bytes) : null;
                }
                finally
                {
                    Marshal.FreeHGlobal(read);
                }
            }
            finally
            {
                Com.Release(stream);
                Com.Release(storage);
            }
        }

        // Только обычные статические DIB 24/32 bpp. Не отдаём Word непроверенный заголовок или необъявленные байты.
        internal static OutlookDibPicture? ParseBitmap(byte[] bytes)
        {
            if (bytes.Length < BitmapFileHeader + BitmapInfoHeader || bytes.Length > MaxBitmapBytes
                || bytes[0] != 'B' || bytes[1] != 'M' || BitConverter.ToInt32(bytes, 14) != BitmapInfoHeader
                || BitConverter.ToInt32(bytes, 10) != BitmapFileHeader + BitmapInfoHeader
                || BitConverter.ToInt16(bytes, 26) != 1 || BitConverter.ToInt32(bytes, 30) != 0
                || BitConverter.ToInt32(bytes, 46) != 0)
            {
                return null;
            }

            int width = BitConverter.ToInt32(bytes, 18), height = BitConverter.ToInt32(bytes, 22);
            int bits = BitConverter.ToInt16(bytes, 28), size = BitConverter.ToInt32(bytes, 2);
            if (width <= 0 || width > 8192 || height <= 0 || height > 8192 || (bits != 24 && bits != 32))
            {
                return null;
            }

            int stride = (width * bits + 31) / 32 * 4;
            int expected = BitmapFileHeader + BitmapInfoHeader + stride * height;
            return size == bytes.Length && size == expected ? new OutlookDibPicture(bytes, size, width, height, bits, stride) : null;
        }

        public int RtfPayloadSize => (_size - BitmapFileHeader) * 2;

        public void WriteRtf(Stream target)
        {
            const int DefaultTwipsPerPixel = 15;
            int goalWidth = DisplayTwips(_width, BitConverter.ToInt32(_bitmap, 38));
            int goalHeight = DisplayTwips(_height, BitConverter.ToInt32(_bitmap, 42));
            string header = FormattableString.Invariant($"{{\\pict\\dibitmap0\\wbmbitspixel{_bits}\\wbmplanes1\\wbmwidthbytes{_stride}\\picw{_width}\\pich{_height}\\picwgoal{goalWidth}\\pichgoal{goalHeight} ");
            OutlookRtfRaster.WritePicture(target, header, _bitmap, BitmapFileHeader, _size);

            int DisplayTwips(int pixels, int pixelsPerMeter) => pixelsPerMeter >= 1000 && pixelsPerMeter <= 100000
                ? (int)Math.Round(pixels * (1440.0 / 0.0254) / pixelsPerMeter)
                : pixels * DefaultTwipsPerPixel;
        }

        [DllImport("ole32.dll", CharSet = CharSet.Unicode)]
        private static extern int StgOpenStorage(string name, IntPtr prior, int mode, IntPtr exclude, int reserved, out IStorage? storage);

        [DllImport("ole32.dll")]
        private static extern int ReadClassStg(IStorage storage, out Guid clsid);

        [ComImport, Guid("0000000B-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IStorage
        {
            // Слоты COM идут в порядке IStorage, CreateStream не вызывается.
            [PreserveSig]
            int CreateStream([MarshalAs(UnmanagedType.LPWStr)] string name, int mode, int reserved1, int reserved2, out IStream? stream);

            [PreserveSig]
            int OpenStream([MarshalAs(UnmanagedType.LPWStr)] string name, IntPtr reserved, int mode, int reserved2, out IStream? stream);
        }
    }
}
