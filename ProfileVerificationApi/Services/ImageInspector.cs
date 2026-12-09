namespace ProfileVerificationApi.Services
{
    public enum ImageFormat
    {
        Unknown,
        Jpeg,
        Png,
        Webp
    }

    public struct ImageHeaderInfo
    {
        public ImageFormat Format;
        public int Width;
        public int Height;
    }

    /// <summary>
    /// Identifies the real image format from magic bytes (ignores file name and MIME type) and
    /// reads the pixel dimensions from the header WITHOUT decoding pixels. This lets the API refuse
    /// decompression bombs (tiny file, huge canvas) before OpenCV allocates memory for them.
    /// </summary>
    public static class ImageInspector
    {
        public static bool TryInspect(byte[] data, out ImageHeaderInfo info)
        {
            info = new ImageHeaderInfo();
            if (data == null || data.Length < 16) return false;

            if (data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF)
            {
                info.Format = ImageFormat.Jpeg;
                return TryReadJpegSize(data, out info.Width, out info.Height);
            }

            if (data.Length >= 24 &&
                data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47 &&
                data[4] == 0x0D && data[5] == 0x0A && data[6] == 0x1A && data[7] == 0x0A)
            {
                info.Format = ImageFormat.Png;
                // First chunk must be IHDR: length(4) "IHDR"(4) width(4 BE) height(4 BE)
                if (data[12] != 'I' || data[13] != 'H' || data[14] != 'D' || data[15] != 'R') return false;
                long w = ReadUInt32BE(data, 16);
                long h = ReadUInt32BE(data, 20);
                if (w <= 0 || h <= 0 || w > int.MaxValue || h > int.MaxValue) return false;
                info.Width = (int)w;
                info.Height = (int)h;
                return true;
            }

            if (data.Length >= 30 &&
                data[0] == 'R' && data[1] == 'I' && data[2] == 'F' && data[3] == 'F' &&
                data[8] == 'W' && data[9] == 'E' && data[10] == 'B' && data[11] == 'P')
            {
                info.Format = ImageFormat.Webp;
                return TryReadWebpSize(data, out info.Width, out info.Height);
            }

            return false;
        }

        private static bool TryReadJpegSize(byte[] d, out int width, out int height)
        {
            width = height = 0;
            int i = 2;
            while (i + 3 < d.Length)
            {
                if (d[i] != 0xFF) return false;          // lost sync: corrupt file
                byte marker = d[i + 1];
                if (marker == 0xFF) { i++; continue; }  // fill byte
                i += 2;

                // Markers with no length field
                if (marker == 0xD8 || marker == 0x01 || (marker >= 0xD0 && marker <= 0xD7)) continue;
                if (marker == 0xD9 || marker == 0xDA) return false; // EOI / SOS before any SOF

                if (i + 1 >= d.Length) return false;
                int segLen = (d[i] << 8) | d[i + 1];
                if (segLen < 2 || i + segLen > d.Length) return false;

                bool isSof = marker >= 0xC0 && marker <= 0xCF &&
                             marker != 0xC4 && marker != 0xC8 && marker != 0xCC;
                if (isSof)
                {
                    if (segLen < 7) return false;
                    height = (d[i + 3] << 8) | d[i + 4];
                    width = (d[i + 5] << 8) | d[i + 6];
                    return width > 0 && height > 0;
                }
                i += segLen;
            }
            return false;
        }

        private static bool TryReadWebpSize(byte[] d, out int width, out int height)
        {
            width = height = 0;
            // Chunk header at offset 12: FourCC(4) size(4 LE), payload at 20
            string fourCc = new string(new[] { (char)d[12], (char)d[13], (char)d[14], (char)d[15] });

            if (fourCc == "VP8 ")
            {
                // 3-byte frame tag, then start code 9D 01 2A, then 14-bit width / height (LE)
                if (d[23] != 0x9D || d[24] != 0x01 || d[25] != 0x2A) return false;
                width = (d[26] | (d[27] << 8)) & 0x3FFF;
                height = (d[28] | (d[29] << 8)) & 0x3FFF;
            }
            else if (fourCc == "VP8L")
            {
                if (d[20] != 0x2F) return false;
                uint bits = (uint)(d[21] | (d[22] << 8) | (d[23] << 16) | (d[24] << 24));
                width = (int)(bits & 0x3FFF) + 1;
                height = (int)((bits >> 14) & 0x3FFF) + 1;
            }
            else if (fourCc == "VP8X")
            {
                // flags(1) reserved(3) canvasWidth-1 (24-bit LE) canvasHeight-1 (24-bit LE)
                width = (d[24] | (d[25] << 8) | (d[26] << 16)) + 1;
                height = (d[27] | (d[28] << 8) | (d[29] << 16)) + 1;
            }
            else
            {
                return false;
            }
            return width > 0 && height > 0;
        }

        private static long ReadUInt32BE(byte[] d, int o)
        {
            return ((long)d[o] << 24) | ((long)d[o + 1] << 16) | ((long)d[o + 2] << 8) | d[o + 3];
        }
    }
}
