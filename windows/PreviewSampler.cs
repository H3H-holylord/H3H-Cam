namespace S8Cam;

/// <summary>Reusable BGRA preview from the existing output decoder, before studio effects.
/// Fixed-point bilinear sampling keeps preview work small without a second video decoder.</summary>
public sealed class PreviewSampler {
    private byte[]? pixels;
    private int[]? columns;
    private int[]? nv12MapX;
    private int sourceWidth, previewWidth;
    private int nv12SourceWidth, nv12TargetWidth;
    public unsafe byte[] Sample(byte[] source, int width, int height, int targetWidth, int targetHeight) {
        if (source.Length < checked(width*height*4) || width < 1 || height < 1 || targetWidth < 1 || targetHeight < 1)
            throw new ArgumentException("Invalid preview dimensions/buffer");
        int size = checked(targetWidth*targetHeight*4);
        if (pixels == null || pixels.Length != size) pixels = new byte[size];
        if (columns == null || sourceWidth != width || previewWidth != targetWidth) {
            columns = new int[targetWidth*3]; sourceWidth=width; previewWidth=targetWidth;
            for (int x=0; x<targetWidth; x++) {
                long sx=Math.Clamp(((2L*x+1)*width*128/targetWidth)-128, 0, (width-1L)*256);
                columns[x*3]=(int)(sx>>8)*4;
                columns[x*3+1]=Math.Min((int)(sx>>8)+1,width-1)*4;
                columns[x*3+2]=(int)(sx&255);
            }
        }
        fixed (byte* src = source, dst = pixels) {
            for (int y=0; y<targetHeight; y++) {
                long sy = Math.Clamp(((2L*y+1)*height*128/targetHeight)-128, 0, (height-1L)*256);
                int y0=(int)(sy>>8), y1=Math.Min(y0+1, height-1), fy=(int)(sy&255);
                for (int x=0; x<targetWidth; x++) {
                    int x0=columns[x*3], x1=columns[x*3+1], fx=columns[x*3+2];
                    byte* a=src+y0*width*4+x0; byte* b=src+y0*width*4+x1;
                    byte* c=src+y1*width*4+x0; byte* d=src+y1*width*4+x1;
                    byte* target=dst+(y*targetWidth+x)*4;
                    for (int channel=0; channel<4; channel++) {
                        int top=a[channel]*(256-fx)+b[channel]*fx;
                        int bottom=c[channel]*(256-fx)+d[channel]*fx;
                        target[channel]=(byte)((top*(256-fy)+bottom*fy+32768)>>16);
                    }
                }
            }
        }
        return pixels;
    }

    public unsafe byte[] SampleNv12(byte[] source, int width, int height, int targetWidth, int targetHeight) {
        if (width < 2 || height < 2 || (width&1)!=0 || (height&1)!=0 || targetWidth < 1 || targetHeight < 1 ||
            source.Length < checked(width*height*3/2))
            throw new ArgumentException("Invalid preview dimensions/buffer");
        int size = checked(targetWidth*targetHeight*4);
        if (pixels == null || pixels.Length != size) pixels = new byte[size];

        // Предвычисляем таблицу X-координат (исключает 31 млн целочисленных делений в секунду на 60 FPS).
        if (nv12MapX == null || nv12SourceWidth != width || nv12TargetWidth != targetWidth) {
            nv12MapX = new int[targetWidth];
            nv12SourceWidth = width;
            nv12TargetWidth = targetWidth;
            for (int x = 0; x < targetWidth; x++) {
                int sx = x * width / targetWidth;
                nv12MapX[x] = sx >= width ? width - 1 : sx;
            }
        }

        fixed (byte* src = source, dst = pixels)
        fixed (int* mapX = nv12MapX) {
            int uvOffset = width * height;
            for (int y = 0; y < targetHeight; y++) {
                int sy = y * height / targetHeight;
                if (sy >= height) sy = height - 1;
                byte* yPtr = src + sy * width;
                byte* uvPtr = src + uvOffset + (sy >> 1) * width;
                byte* dPtr = dst + y * targetWidth * 4;

                for (int x = 0; x < targetWidth; x++) {
                    int sx = mapX[x];
                    int yVal = yPtr[sx];
                    int uvIdx = sx & ~1;
                    int u = uvPtr[uvIdx] - 128;
                    int v = uvPtr[uvIdx + 1] - 128;

                    int c = yVal > 16 ? (yVal - 16) * 298 + 128 : 128;
                    int r = (c + 409 * v) >> 8;
                    int g = (c - 100 * u - 208 * v) >> 8;
                    int b = (c + 516 * u) >> 8;

                    dPtr[0] = (byte)(b < 0 ? 0 : (b > 255 ? 255 : b));
                    dPtr[1] = (byte)(g < 0 ? 0 : (g > 255 ? 255 : g));
                    dPtr[2] = (byte)(r < 0 ? 0 : (r > 255 ? 255 : r));
                    dPtr[3] = 255;
                    dPtr += 4;
                }
            }
        }
        return pixels;
    }
}
