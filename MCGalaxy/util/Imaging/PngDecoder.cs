/*
    Copyright 2015-2024 MCGalaxy
        
    Dual-licensed under the Educational Community License, Version 2.0 and
    the GNU General Public License, Version 3 (the "Licenses"); you may
    not use this file except in compliance with the Licenses. You may
    obtain a copy of the Licenses at
    
    https://opensource.org/license/ecl-2-0/
    https://www.gnu.org/licenses/gpl-3.0.html
    
    Unless required by applicable law or agreed to in writing,
    software distributed under the Licenses are distributed on an "AS IS"
    BASIS, WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express
    or implied. See the Licenses for the specific language governing
    permissions and limitations under the Licenses.
 */
using System;
using System.IO;
using System.IO.Compression;
using MCGalaxy.Util;

namespace MCGalaxy.Util.Imaging
{
    public unsafe class PngDecoder : ImageDecoder
    {
        int bytesPerPixel;
        RowExpander rowExpander;
        int scanline_size;
        
        /*########################################################################################################################*
         *------------------------------------------------------PNG common---------------------------------------------------------*
         *#########################################################################################################################*/
        const int IHDR_SIZE    = 13;
        const int MAX_PALETTE  = 256;
        const int MAX_PNG_DIMS = 32768;
       

        // PNG spec - 5.2 PNG signature
        static byte[] pngSig = new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 };

        public static bool DetectHeader(byte[] data) {
            return MatchesSignature(data, pngSig);
        }
        
        
        const int PNG_COLOR_GRAYSCALE   = 0;
        const int PNG_COLOR_RGB         = 2;
        const int PNG_COLOR_INDEXED     = 3;
        const int PNG_COLOR_GRAYSCALE_A = 4;
        const int PNG_COLOR_RGB_A       = 6;

        // rescales a 'bits per sample' value to 8 bits per sample
        static int RescaledValue(byte bitsPerSample, byte[] src, int offset) {
            // NOTE: value is always encoded as 16 bit unsigned integer, even when bps <= 8           
            if (bitsPerSample == 16) 
                return src[offset]; // higher 8 bits of 16 bit samples
            
            int value = src[offset + 1];         
            switch (bitsPerSample) {
                case 1:  return value * SCALE_1BPP;
                case 2:  return value * SCALE_2BPP;
                case 4:  return value * SCALE_4BPP;
                default: return value;
            }
        }

        static byte[] samplesPerPixel = new byte [] { 1, 0, 3, 1, 2, 0, 4 };
        
        public override Bitmap2D Decode(byte[] src) {
            byte colorspace = 0xFF;
            byte bitsPerSample = 0;

            Pixel trnsColor = Pixel.BLACK;
            Pixel[] palette = null;

            Bitmap2D bmp = new Bitmap2D();
            MemoryStream all_idats = new MemoryStream();
            bool reachedEnd  = false;
            
            SetBuffer(src);
            if (!DetectHeader(src)) Fail("sig invalid");
            AdvanceOffset(pngSig.Length);
            
            while (!reachedEnd)
            {
                int offset   = AdvanceOffset(4 + 4);
                int dataSize = MemUtils.ReadI32_BE(src, offset + 0);
                int fourCC   = MemUtils.ReadI32_BE(src, offset + 4);
                if (dataSize < 0) Fail("data size");

                switch (fourCC) {
                        // 11.2.2 IHDR Image header
                    case ('I'<<24)|('H'<<16)|('D'<<8)|'R':
                        {
                            if (dataSize != IHDR_SIZE) Fail("Header size");
                            offset = AdvanceOffset(IHDR_SIZE);

                            bmp.Width  = MemUtils.ReadI32_BE(src, offset + 0);
                            bmp.Height = MemUtils.ReadI32_BE(src, offset + 4);
                            
                            if (bmp.Width <= 0 || bmp.Height <= 0) Fail("pixels size must be >= 0");
                            if (bmp.Width  > MAX_PNG_DIMS) Fail("too wide");
                            if (bmp.Height > MAX_PNG_DIMS) Fail("too tall");

                            bitsPerSample = src[offset + 8];
                            colorspace    = src[offset + 9];

                            if (rowExpander != null) Fail("multiple headers");
                            rowExpander = GetRowExpander(colorspace, bitsPerSample);
                            if (rowExpander == null) Fail("Unsupported colorspace/bpp " + colorspace + "," + bitsPerSample);

                            if (src[offset + 10] != 0) Fail("Compression method");
                            if (src[offset + 11] != 0) Fail("Filter");
                            if (src[offset + 12] != 0) Fail("Interlaced unsupported");

                            bytesPerPixel = ((samplesPerPixel[colorspace] * bitsPerSample) + 7) >> 3;
                            scanline_size = ((samplesPerPixel[colorspace] * bitsPerSample * bmp.Width) + 7) >> 3;
                            bmp.AllocatePixels();
                        } break;

                        // 11.2.3 PLTE Palette
                    case ('P'<<24)|('L'<<16)|('T'<<8)|'E':
                        {
                            if (dataSize > MAX_PALETTE * 3) Fail("Palette size");
                            if ((dataSize % 3) != 0)        Fail("Palette align");

                            offset  = AdvanceOffset(dataSize);
                            palette = palette ?? CreatePalette();

                            for (int i = 0; i < dataSize; i += 3)
                            {
                                palette[i / 3].R = src[offset + i    ];
                                palette[i / 3].G = src[offset + i + 1];
                                palette[i / 3].B = src[offset + i + 2];
                            }
                        } break;

                        // 11.3.2.1 tRNS Transparency
                    case ('t'<<24)|('R'<<16)|('N'<<8)|'S':
                        {
                            if (colorspace == PNG_COLOR_GRAYSCALE) {
                                if (dataSize != 2) Fail("tRNS size");

                                offset = AdvanceOffset(dataSize);

                                // RGB is always two bytes
                                int rgb   = RescaledValue(bitsPerSample, src, offset + 0);
                                trnsColor = new Pixel((byte)rgb, (byte)rgb, (byte)rgb, 0);
                            } else if (colorspace == PNG_COLOR_INDEXED) {
                                if (dataSize > MAX_PALETTE) Fail("tRNS size");

                                offset  = AdvanceOffset(dataSize);
                                palette = palette ?? CreatePalette();

                                // Set alpha component of palette
                                for (int i = 0; i < dataSize; i++)
                                {
                                    palette[i].A = src[offset + i];
                                }
                            } else if (colorspace == PNG_COLOR_RGB) {
                                if (dataSize != 6) Fail("tRNS size");

                                offset = AdvanceOffset(dataSize);

                                // R,G,B are always two bytes
                                int r = RescaledValue(bitsPerSample, src, offset + 0);
                                int g = RescaledValue(bitsPerSample, src, offset + 2);
                                int b = RescaledValue(bitsPerSample, src, offset + 4);
                                trnsColor = new Pixel((byte)r, (byte)g, (byte)b, 0);
                            } else {
                                Fail("tRNS/colorspace combination");
                            }
                        } break;

                        // 11.2.4 IDAT Image data
                    case ('I'<<24)|('D'<<16)|('A'<<8)|'T':
                        {
                            if (!read_zlib_header) {
                                SkipZLibHeader(src);
                                dataSize -= 2;
                            }
                            
                            offset = AdvanceOffset(dataSize);
                            all_idats.Write(src, offset, dataSize);
                        } break;

                    case ('I'<<24)|('E'<<16)|('N'<<8)|'D':
                        reachedEnd = true;
                        break;

                    default:
                        AdvanceOffset(dataSize);
                        break;
                }

                AdvanceOffset(4); // Skip CRC32
            }
            
            all_idats.Position = 0;
            using (DeflateStream comp = new DeflateStream(all_idats, CompressionMode.Decompress))
            {
                DecompressImage(comp, bmp, palette, trnsColor);
            }
            return bmp;
        }
        
        static Pixel[] CreatePalette() {
            Pixel[] pal = new Pixel[MAX_PALETTE];
            
            for (int i = 0; i < pal.Length; i++) pal[i] = Pixel.BLACK;
            return pal;
        }
        
        void DecompressImage(Stream src, Bitmap2D bmp, Pixel[] palette, Pixel trnsColor) {
            if (bmp.Pixels == null) Fail("no data");
            
            // TODO offset by 1 so one less read call
            byte[] line  = new byte[scanline_size];
            byte[] prior = new byte[scanline_size];
            byte[] one   = new byte[1]; // stream.ReadByte() allocates one byte array each time called

            fixed (Pixel* dst = bmp.Pixels)
            {
                for (int y = 0; y < bmp.Height; y++)
                {
                    int read = src.Read(one, 0, 1);
                    if (read == 0) Fail("scanline");
                    
                    byte method = one[0];
                    if (method > PNG_FILTER_PAETH) Fail("Scanline");
                    StreamUtils.ReadFully(src, line, 0, scanline_size);

                    ReconstructRow(method, bytesPerPixel, line, prior, scanline_size);
                    rowExpander(bmp.Width, palette, line, dst + y * bmp.Width);
                    
                    // Swap current and prior line
                    byte[] tmp = line; line = prior; prior = tmp;
                }
            }

            if (trnsColor.A == 0) MakeTransparent(bmp.Pixels, trnsColor);
            return;
        }

        // Sets alpha to 0 for any pixels in the bitmap whose RGB is same as color
        static void MakeTransparent(Pixel[] img, Pixel color)
        {
            for (int i = 0; i < img.Length; i++)
            {
                if (img[i].R != color.R) continue;
                if (img[i].G != color.G) continue;
                if (img[i].B != color.B) continue;
                
                img[i].A = 0;
            }
        }
        
        
        bool read_zlib_header;
        void SkipZLibHeader(byte[] src) {
            int offset = AdvanceOffset(2);
            
            byte method = src[offset + 0];
            if ((method & 0x0F) != 0x08) Fail("Zlib method");
            // Upper 4 bits are window size
            
            byte flags = src[offset + 1];
            if ((flags & 0x20) != 0) Fail("Zlip flags");
            
            read_zlib_header = true;
        }
        
        
        #region Row filtering        
        const int PNG_FILTER_NONE    = 0;
        const int PNG_FILTER_SUB     = 1;
        const int PNG_FILTER_UP      = 2;
        const int PNG_FILTER_AVERAGE = 3;
        const int PNG_FILTER_PAETH   = 4;
        
        static void ReconstructRow(byte type, int bytesPerPixel, byte[] line, byte[] prior, int lineLen) {
            int i, j;
            
            switch (type) {
                case PNG_FILTER_SUB:
                    for (i = bytesPerPixel, j = 0; i < lineLen; i++, j++)
                    {
                        line[i] += line[j];
                    }
                    return;

                case PNG_FILTER_UP:
                    for (i = 0; i < lineLen; i++)
                    {
                        line[i] += prior[i];
                    }
                    return;

                case PNG_FILTER_AVERAGE:
                    for (i = 0; i < bytesPerPixel; i++)
                    {
                        line[i] += (byte)(prior[i] >> 1);
                    }
                    for (j = 0; i < lineLen; i++, j++)
                    {
                        line[i] += (byte)((prior[i] + line[j]) >> 1);
                    }
                    return;

                case PNG_FILTER_PAETH:
                    /* TODO: verify this is right */
                    for (i = 0; i < bytesPerPixel; i++)
                    {
                        line[i] += prior[i];
                    }
                    for (j = 0; i < lineLen; i++, j++)
                    {
                        byte a = line[j], b = prior[i], c = prior[j];
                        int p  = a + b - c;
                        
                        int pa = Math.Abs(p - a);
                        int pb = Math.Abs(p - b);
                        int pc = Math.Abs(p - c);

                        if (pa <= pb && pa <= pc) { line[i] += a; }
                        else if (pb <= pc) {        line[i] += b; }
                        else {                      line[i] += c; }
                    }
                    return;
            }
        }
        #endregion
        

        #region Row expansion
        delegate void RowExpander(int width, Pixel[] palette, byte[] src, Pixel* dst);

        static int Get_1BPP(byte[] src, int i) {
            int j = 7 - (i & 7);
            return (src[i >> 3] >> j) & 0x01;
        }
        
        static int Get_2BPP(byte[] src, int i) {
            int j = (3 - (i & 3)) * 2;
            return (src[i >> 2] >> j) & 0x03;
        }
        
        static int Get_4BPP(byte[] src, int i) {
            int j = (1 - (i & 1)) * 4;
            return (src[i >> 1] >> j) & 0x0F;
        }
        
        const byte SCALE_1BPP = 255;
        const byte SCALE_2BPP =  85;
        const byte SCALE_4BPP =  17;

        static void Expand_GRAYSCALE_1(int width, Pixel[] palette, byte[] src, Pixel* dst) {
            for (int i = 0; i < width; i++)
            {
                byte rgb = (byte)(Get_1BPP(src, i) * SCALE_1BPP);
                dst[i]   = new Pixel(rgb, rgb, rgb, 255);
            }
        }

        static void Expand_GRAYSCALE_2(int width, Pixel[] palette, byte[] src, Pixel* dst) {
            for (int i = 0; i < width; i++)
            {
                byte rgb = (byte)(Get_2BPP(src, i) * SCALE_2BPP);
                dst[i]   = new Pixel(rgb, rgb, rgb, 255);
            }
        }

        static void Expand_GRAYSCALE_4(int width, Pixel[] palette, byte[] src, Pixel* dst) {
            for (int i = 0; i < width; i++)
            {
                byte rgb = (byte)(Get_4BPP(src, i) * SCALE_4BPP);
                dst[i]   = new Pixel(rgb, rgb, rgb, 255);
            }
        }

        static void Expand_GRAYSCALE_8(int width, Pixel[] palette, byte[] src, Pixel* dst) {
            for (int i = 0; i < width; i++)
            {
                byte rgb = src[i];
                dst[i]   = new Pixel(rgb, rgb, rgb, 255);
            }
        }

        static void Expand_GRAYSCALE_16(int width, Pixel[] palette, byte[] src, Pixel* dst) {
            for (int i = 0; i < width; i++)
            {
                byte rgb = src[i * 2]; // higher 8 bits of 16 bit samples
                dst[i]   = new Pixel(rgb, rgb, rgb, 255);
            }
        }

        static void Expand_RGB_8(int width, Pixel[] palette, byte[] src, Pixel* dst) {
            for (int i = 0; i < width; i++)
            {
                byte r = src[i * 3 + 0];
                byte g = src[i * 3 + 1];
                byte b = src[i * 3 + 2];
                dst[i] = new Pixel(r, g, b, 255);
            }
        }
        
        static void Expand_RGB_16(int width, Pixel[] palette, byte[] src, Pixel* dst) {
            for (int i = 0; i < width; i++)
            {
                byte r = src[i * 6 + 0]; // higher 8 bits of 16 bit samples
                byte g = src[i * 6 + 2]; // higher 8 bits of 16 bit samples
                byte b = src[i * 6 + 4]; // higher 8 bits of 16 bit samples
                dst[i] = new Pixel(r, g, b, 255);
            }
        }

        static void Expand_INDEXED_1(int width, Pixel[] palette, byte[] src, Pixel* dst) {
            for (int i = 0; i < width; i++) { dst[i] = palette[Get_1BPP(src, i)]; }
        }

        static void Expand_INDEXED_2(int width, Pixel[] palette, byte[] src, Pixel* dst) {
            for (int i = 0; i < width; i++) { dst[i] = palette[Get_2BPP(src, i)]; }
        }

        static void Expand_INDEXED_4(int width, Pixel[] palette, byte[] src, Pixel* dst) {
            for (int i = 0; i < width; i++) { dst[i] = palette[Get_4BPP(src, i)]; }
        }

        static void Expand_INDEXED_8(int width, Pixel[] palette, byte[] src, Pixel* dst) {
            for (int i = 0; i < width; i++) { dst[i] = palette[src[i]]; }
        }

        static void Expand_GRAYSCALE_A_8(int width, Pixel[] palette, byte[] src, Pixel* dst) {
            for (int i = 0; i < width; i++)
            {
                byte rgb = src[i * 2 + 0];
                byte a   = src[i * 2 + 1];
                dst[i] = new Pixel(rgb, rgb, rgb, a);
            }
        }

        static void Expand_GRAYSCALE_A_16(int width, Pixel[] palette, byte[] src, Pixel* dst) {
            for (int i = 0; i < width; i++)
            {
                byte rgb = src[i * 4 + 0]; // higher 8 bits of 16 bit samples
                byte a   = src[i * 4 + 2]; // higher 8 bits of 16 bit samples
                dst[i] = new Pixel(rgb, rgb, rgb, a);
            }
        }

        static void Expand_RGB_A_8(int width, Pixel[] palette, byte[] src, Pixel* dst) {
            for (int i = 0; i < width; i++)
            {
                byte r = src[i * 4 + 0];
                byte g = src[i * 4 + 1];
                byte b = src[i * 4 + 2];
                byte a = src[i * 4 + 3];
                dst[i] = new Pixel(r, g, b, a);
            }
        }

        static void Expand_RGB_A_16(int width, Pixel[] palette, byte[] src, Pixel* dst) {
            for (int i = 0; i < width; i++)
            {
                byte r = src[i * 8 + 0]; // higher 8 bits of 16 bit samples
                byte g = src[i * 8 + 2]; // higher 8 bits of 16 bit samples
                byte b = src[i * 8 + 4]; // higher 8 bits of 16 bit samples
                byte a = src[i * 8 + 6]; // higher 8 bits of 16 bit samples
                dst[i] = new Pixel(r, g, b, a);
            }
        }
        

        static RowExpander GetRowExpander(byte colorspace, byte bitsPerSample) {
            switch (colorspace) {
                case PNG_COLOR_GRAYSCALE:
                    switch (bitsPerSample) {
                            case 1:  return Expand_GRAYSCALE_1;
                            case 2:  return Expand_GRAYSCALE_2;
                            case 4:  return Expand_GRAYSCALE_4;
                            case 8:  return Expand_GRAYSCALE_8;
                            case 16: return Expand_GRAYSCALE_16;
                    }
                    return null;

                case PNG_COLOR_RGB:
                    switch (bitsPerSample) {
                            case 8:  return Expand_RGB_8;
                            case 16: return Expand_RGB_16;
                    }
                    return null;

                case PNG_COLOR_INDEXED:
                    switch (bitsPerSample) {
                            case 1: return Expand_INDEXED_1;
                            case 2: return Expand_INDEXED_2;
                            case 4: return Expand_INDEXED_4;
                            case 8: return Expand_INDEXED_8;
                    }
                    return null;

                case PNG_COLOR_GRAYSCALE_A:
                    switch (bitsPerSample) {
                            case 8:  return Expand_GRAYSCALE_A_8;
                            case 16: return Expand_GRAYSCALE_A_16;
                    }
                    return null;

                case PNG_COLOR_RGB_A:
                    switch (bitsPerSample) {
                            case 8:  return Expand_RGB_A_8;
                            case 16: return Expand_RGB_A_8;
                    }
                    return null;
            }
            return null;
        }
        #endregion
    }
}