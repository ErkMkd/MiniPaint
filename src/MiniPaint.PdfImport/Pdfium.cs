using System.Runtime.InteropServices;
using System.Text;

namespace MiniPaint.PdfImport;

/// <summary>The functions of PDFium this project uses. PDFium runs one call at a time: see <see cref="Gate"/>.</summary>
internal static unsafe partial class Pdfium
{
    private const string Library = "pdfium";

    public static readonly Lock Gate = new();

    public const int Text = 1, Path = 2, Image = 3, Shading = 4, Form = 5;
    public const int LineTo = 0, BezierTo = 1, MoveTo = 2;
    public const int ErrorPassword = 4, ErrorSecurity = 5;
    public const int FormatRgba = 4, ReverseByteOrder = 0x10;

    [StructLayout(LayoutKind.Sequential)]
    public struct Matrix
    {
        public float A, B, C, D, E, F;

        public static readonly Matrix Identity = new() { A = 1, D = 1 };

        public readonly (double X, double Y) Map(double x, double y) => (A * x + C * y + E, B * x + D * y + F);

        /// <summary>This one first, then <paramref name="next"/>.</summary>
        public readonly Matrix Then(Matrix next) => new()
        {
            A = A * next.A + B * next.C, B = A * next.B + B * next.D,
            C = C * next.A + D * next.C, D = C * next.B + D * next.D,
            E = E * next.A + F * next.C + next.E, F = E * next.B + F * next.D + next.F
        };
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Rect
    {
        public float Left, Top, Right, Bottom;
    }

    static Pdfium() => FPDF_InitLibrary();

    /// <summary>A UTF-8 string that a function writes into a buffer.</summary>
    public static string ReadName(delegate*<IntPtr, byte*, nuint, nuint> function, IntPtr handle)
    {
        nuint length = function(handle, null, 0);
        if (length <= 1) return "";
        var buffer = new byte[length];
        fixed (byte* p = buffer)
            function(handle, p, length);
        return Encoding.UTF8.GetString(buffer, 0, (int)length - 1);
    }

    [LibraryImport(Library)] private static partial void FPDF_InitLibrary();
    [LibraryImport(Library)] public static partial uint FPDF_GetLastError();
    [LibraryImport(Library)] public static partial IntPtr FPDF_LoadMemDocument64(byte* data, nuint size, byte* password);
    [LibraryImport(Library)] public static partial void FPDF_CloseDocument(IntPtr document);
    [LibraryImport(Library)] public static partial int FPDF_GetPageCount(IntPtr document);
    [LibraryImport(Library)] public static partial IntPtr FPDF_LoadPage(IntPtr document, int index);
    [LibraryImport(Library)] public static partial void FPDF_ClosePage(IntPtr page);
    [LibraryImport(Library)] public static partial float FPDF_GetPageWidthF(IntPtr page);
    [LibraryImport(Library)] public static partial float FPDF_GetPageHeightF(IntPtr page);
    [LibraryImport(Library)] public static partial int FPDF_PageToDevice(IntPtr page, int startX, int startY, int sizeX, int sizeY, int rotate, double x, double y, out int deviceX, out int deviceY);
    [LibraryImport(Library)] public static partial int FPDFPage_GetAnnotCount(IntPtr page);
    [LibraryImport(Library)] public static partial int FPDFPage_Flatten(IntPtr page, int flag);

    [LibraryImport(Library)] public static partial IntPtr FPDFBitmap_CreateEx(int width, int height, int format, byte* pixels, int stride);
    [LibraryImport(Library)] public static partial void FPDFBitmap_Destroy(IntPtr bitmap);
    [LibraryImport(Library)] public static partial void FPDF_RenderPageBitmapWithMatrix(IntPtr bitmap, IntPtr page, in Matrix matrix, in Rect clip, int flags);

    [LibraryImport(Library)] public static partial int FPDFPage_CountObjects(IntPtr page);
    [LibraryImport(Library)] public static partial IntPtr FPDFPage_GetObject(IntPtr page, int index);
    [LibraryImport(Library)] public static partial int FPDFFormObj_CountObjects(IntPtr form);
    [LibraryImport(Library)] public static partial IntPtr FPDFFormObj_GetObject(IntPtr form, uint index);
    [LibraryImport(Library)] public static partial int FPDFPageObj_GetType(IntPtr item);
    [LibraryImport(Library)] public static partial int FPDFPageObj_SetIsActive(IntPtr item, int active);
    [LibraryImport(Library)] public static partial int FPDFPageObj_GetMatrix(IntPtr item, out Matrix matrix);
    [LibraryImport(Library)] public static partial int FPDFPageObj_GetBounds(IntPtr item, out float left, out float bottom, out float right, out float top);
    [LibraryImport(Library)] public static partial int FPDFPageObj_GetFillColor(IntPtr item, out uint r, out uint g, out uint b, out uint a);
    [LibraryImport(Library)] public static partial int FPDFPageObj_GetStrokeColor(IntPtr item, out uint r, out uint g, out uint b, out uint a);
    [LibraryImport(Library)] public static partial int FPDFPageObj_GetStrokeWidth(IntPtr item, out float width);

    [LibraryImport(Library)] public static partial int FPDFPath_GetDrawMode(IntPtr path, out int fillMode, out int stroke);
    [LibraryImport(Library)] public static partial int FPDFPath_CountSegments(IntPtr path);
    [LibraryImport(Library)] public static partial IntPtr FPDFPath_GetPathSegment(IntPtr path, int index);
    [LibraryImport(Library)] public static partial int FPDFPathSegment_GetPoint(IntPtr segment, out float x, out float y);
    [LibraryImport(Library)] public static partial int FPDFPathSegment_GetType(IntPtr segment);
    [LibraryImport(Library)] public static partial int FPDFPathSegment_GetClose(IntPtr segment);

    [LibraryImport(Library)] public static partial IntPtr FPDFText_LoadPage(IntPtr page);
    [LibraryImport(Library)] public static partial void FPDFText_ClosePage(IntPtr text);
    [LibraryImport(Library)] public static partial int FPDFText_CountChars(IntPtr text);
    [LibraryImport(Library)] public static partial uint FPDFText_GetUnicode(IntPtr text, int index);
    [LibraryImport(Library)] public static partial int FPDFText_IsGenerated(IntPtr text, int index);
    [LibraryImport(Library)] public static partial int FPDFText_IsHyphen(IntPtr text, int index);
    [LibraryImport(Library)] public static partial IntPtr FPDFText_GetTextObject(IntPtr text, int index);
    [LibraryImport(Library)] public static partial double FPDFText_GetFontSize(IntPtr text, int index);
    [LibraryImport(Library)] public static partial int FPDFText_GetMatrix(IntPtr text, int index, out Matrix matrix);
    [LibraryImport(Library)] public static partial int FPDFText_GetCharOrigin(IntPtr text, int index, out double x, out double y);
    [LibraryImport(Library)] public static partial int FPDFText_GetLooseCharBox(IntPtr text, int index, out Rect box);
    [LibraryImport(Library)] public static partial IntPtr FPDFTextObj_GetFont(IntPtr item);
    [LibraryImport(Library)] public static partial int FPDFTextObj_GetTextRenderMode(IntPtr item);

    [LibraryImport(Library)] private static partial nuint FPDFFont_GetBaseFontName(IntPtr font, byte* buffer, nuint length);
    [LibraryImport(Library)] public static partial int FPDFFont_GetIsEmbedded(IntPtr font);
    [LibraryImport(Library)] public static partial int FPDFFont_GetWeight(IntPtr font);
    [LibraryImport(Library)] public static partial int FPDFFont_GetFlags(IntPtr font);
    [LibraryImport(Library)] public static partial int FPDFFont_GetFontData(IntPtr font, byte* buffer, nuint length, out nuint needed);
    [LibraryImport(Library)] public static partial int FPDFFont_GetAscent(IntPtr font, float size, out float ascent);
    [LibraryImport(Library)] public static partial int FPDFFont_GetDescent(IntPtr font, float size, out float descent);
    [LibraryImport(Library)] public static partial int FPDFFont_GetGlyphWidth(IntPtr font, uint character, float size, out float width);
    [LibraryImport(Library)] public static partial IntPtr FPDFFont_GetGlyphPath(IntPtr font, uint character, float size);
    [LibraryImport(Library)] public static partial int FPDFGlyphPath_CountGlyphSegments(IntPtr path);
    [LibraryImport(Library)] public static partial IntPtr FPDFGlyphPath_GetGlyphPathSegment(IntPtr path, int index);

    public static string BaseFontName(IntPtr font) => ReadName(&FPDFFont_GetBaseFontName, font);
}
