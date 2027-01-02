using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace Arctis.Imaging
{
    // VP8 key frames as WebP stores them: boolean-coded modes and coefficients, intra prediction, the inverse DCT and WHT,
    // the simple or normal loop filter, then libwebp's fancy 4:2:0 upsampling into RGBA.
    internal static class Vp8Decoder
    {
        // prediction modes; 16x16 and chroma use the first four, and the last three are DC at the frame's edges
        private const int DcPred = 0, TmPred = 1, VePred = 2, HePred = 3, RdPred = 4, VrPred = 5, LdPred = 6, VlPred = 7, HdPred = 8, HuPred = 9;
        private const int DcNoTop = 10, DcNoLeft = 11, DcNoTopLeft = 12;
        private const int TypeI16Ac = 0, TypeY2 = 1, TypeChroma = 2, TypeI4 = 3;
        private const int ProbaCount = 4 * 8 * 3 * 11;

        // rows of the sample window, the ones kept from the macroblock row above first, and the spare samples beside each row
        private const int LumaKept = 8, ChromaKept = 4, LumaRows = LumaKept + 16, ChromaRows = ChromaKept + 8, Margin = 32;

        private static ReadOnlySpan<byte> DcTable => new byte[]
        {
            4, 5, 6, 7, 8, 9, 10, 10, 11, 12, 13, 14, 15, 16, 17, 17, 18, 19, 20, 20, 21, 21, 22, 22, 23, 23, 24, 25, 25, 26, 27, 28,
            29, 30, 31, 32, 33, 34, 35, 36, 37, 37, 38, 39, 40, 41, 42, 43, 44, 45, 46, 46, 47, 48, 49, 50, 51, 52, 53, 54, 55, 56, 57, 58,
            59, 60, 61, 62, 63, 64, 65, 66, 67, 68, 69, 70, 71, 72, 73, 74, 75, 76, 76, 77, 78, 79, 80, 81, 82, 83, 84, 85, 86, 87, 88, 89,
            91, 93, 95, 96, 98, 100, 101, 102, 104, 106, 108, 110, 112, 114, 116, 118, 122, 124, 126, 128, 130, 132, 134, 136, 138, 140, 143, 145, 148, 151, 154, 157
        };

        private static ReadOnlySpan<ushort> AcTable => new ushort[]
        {
            4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31, 32, 33, 34, 35,
            36, 37, 38, 39, 40, 41, 42, 43, 44, 45, 46, 47, 48, 49, 50, 51, 52, 53, 54, 55, 56, 57, 58, 60, 62, 64, 66, 68, 70, 72, 74, 76,
            78, 80, 82, 84, 86, 88, 90, 92, 94, 96, 98, 100, 102, 104, 106, 108, 110, 112, 114, 116, 119, 122, 125, 128, 131, 134, 137, 140, 143, 146, 149, 152,
            155, 158, 161, 164, 167, 170, 173, 177, 181, 185, 189, 193, 197, 201, 205, 209, 213, 217, 221, 225, 229, 234, 239, 245, 249, 254, 259, 264, 269, 274, 279, 284
        };

        private static ReadOnlySpan<byte> Zigzag => new byte[] { 0, 1, 4, 8, 5, 2, 3, 6, 9, 12, 13, 10, 7, 11, 14, 15 };

        // where the band of each coefficient position starts in its type's probabilities, with a sentinel past the last
        private static ReadOnlySpan<byte> Bands => new byte[] { 0, 33, 66, 99, 198, 132, 165, 198, 198, 198, 198, 198, 198, 198, 198, 231, 0 };
        private const int TypeSize = 8 * 3 * 11;

        // the non-zero flags above and left of each block: Y2, 16 luma, 4 u, 4 v
        private static ReadOnlySpan<byte> AboveAt => new byte[] { 8, 0, 1, 2, 3, 0, 1, 2, 3, 0, 1, 2, 3, 0, 1, 2, 3, 4, 5, 4, 5, 6, 7, 6, 7 };
        private static ReadOnlySpan<byte> LeftAt => new byte[] { 8, 0, 0, 0, 0, 1, 1, 1, 1, 2, 2, 2, 2, 3, 3, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7 };

        // extra-bit probabilities of the DCT_CAT3..6 tokens, one run each
        private static ReadOnlySpan<byte> CatProbas => new byte[] { 173, 148, 140, 176, 155, 140, 135, 180, 157, 141, 134, 130, 254, 254, 243, 230, 196, 177, 153, 140, 133, 130, 129 };
        private static ReadOnlySpan<byte> CatStarts => new byte[] { 0, 3, 7, 12, 23 };

        // the 4x4 mode tree: a positive entry is the next node, otherwise the negated mode
        private static ReadOnlySpan<sbyte> ModeTree => new sbyte[] { -DcPred, 1, -TmPred, 2, -VePred, 3, 4, 6, -HePred, 5, -RdPred, -VrPred, -LdPred, 7, -VlPred, 8, -HdPred, -HuPred };

        // default coefficient probabilities [type][band][context][11]
        private static ReadOnlySpan<byte> CoeffsProba0 => new byte[]
        {
            128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128,
            253, 136, 254, 255, 228, 219, 128, 128, 128, 128, 128, 189, 129, 242, 255, 227, 213, 255, 219, 128, 128, 128, 106, 126, 227, 252, 214, 209, 255, 255, 128, 128, 128,
            1, 98, 248, 255, 236, 226, 255, 255, 128, 128, 128, 181, 133, 238, 254, 221, 234, 255, 154, 128, 128, 128, 78, 134, 202, 247, 198, 180, 255, 219, 128, 128, 128,
            1, 185, 249, 255, 243, 255, 128, 128, 128, 128, 128, 184, 150, 247, 255, 236, 224, 128, 128, 128, 128, 128, 77, 110, 216, 255, 236, 230, 128, 128, 128, 128, 128,
            1, 101, 251, 255, 241, 255, 128, 128, 128, 128, 128, 170, 139, 241, 252, 236, 209, 255, 255, 128, 128, 128, 37, 116, 196, 243, 228, 255, 255, 255, 128, 128, 128,
            1, 204, 254, 255, 245, 255, 128, 128, 128, 128, 128, 207, 160, 250, 255, 238, 128, 128, 128, 128, 128, 128, 102, 103, 231, 255, 211, 171, 128, 128, 128, 128, 128,
            1, 152, 252, 255, 240, 255, 128, 128, 128, 128, 128, 177, 135, 243, 255, 234, 225, 128, 128, 128, 128, 128, 80, 129, 211, 255, 194, 224, 128, 128, 128, 128, 128,
            1, 1, 255, 128, 128, 128, 128, 128, 128, 128, 128, 246, 1, 255, 128, 128, 128, 128, 128, 128, 128, 128, 255, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128,
            198, 35, 237, 223, 193, 187, 162, 160, 145, 155, 62, 131, 45, 198, 221, 172, 176, 220, 157, 252, 221, 1, 68, 47, 146, 208, 149, 167, 221, 162, 255, 223, 128,
            1, 149, 241, 255, 221, 224, 255, 255, 128, 128, 128, 184, 141, 234, 253, 222, 220, 255, 199, 128, 128, 128, 81, 99, 181, 242, 176, 190, 249, 202, 255, 255, 128,
            1, 129, 232, 253, 214, 197, 242, 196, 255, 255, 128, 99, 121, 210, 250, 201, 198, 255, 202, 128, 128, 128, 23, 91, 163, 242, 170, 187, 247, 210, 255, 255, 128,
            1, 200, 246, 255, 234, 255, 128, 128, 128, 128, 128, 109, 178, 241, 255, 231, 245, 255, 255, 128, 128, 128, 44, 130, 201, 253, 205, 192, 255, 255, 128, 128, 128,
            1, 132, 239, 251, 219, 209, 255, 165, 128, 128, 128, 94, 136, 225, 251, 218, 190, 255, 255, 128, 128, 128, 22, 100, 174, 245, 186, 161, 255, 199, 128, 128, 128,
            1, 182, 249, 255, 232, 235, 128, 128, 128, 128, 128, 124, 143, 241, 255, 227, 234, 128, 128, 128, 128, 128, 35, 77, 181, 251, 193, 211, 255, 205, 128, 128, 128,
            1, 157, 247, 255, 236, 231, 255, 255, 128, 128, 128, 121, 141, 235, 255, 225, 227, 255, 255, 128, 128, 128, 45, 99, 188, 251, 195, 217, 255, 224, 128, 128, 128,
            1, 1, 251, 255, 213, 255, 128, 128, 128, 128, 128, 203, 1, 248, 255, 255, 128, 128, 128, 128, 128, 128, 137, 1, 177, 255, 224, 255, 128, 128, 128, 128, 128,
            253, 9, 248, 251, 207, 208, 255, 192, 128, 128, 128, 175, 13, 224, 243, 193, 185, 249, 198, 255, 255, 128, 73, 17, 171, 221, 161, 179, 236, 167, 255, 234, 128,
            1, 95, 247, 253, 212, 183, 255, 255, 128, 128, 128, 239, 90, 244, 250, 211, 209, 255, 255, 128, 128, 128, 155, 77, 195, 248, 188, 195, 255, 255, 128, 128, 128,
            1, 24, 239, 251, 218, 219, 255, 205, 128, 128, 128, 201, 51, 219, 255, 196, 186, 128, 128, 128, 128, 128, 69, 46, 190, 239, 201, 218, 255, 228, 128, 128, 128,
            1, 191, 251, 255, 255, 128, 128, 128, 128, 128, 128, 223, 165, 249, 255, 213, 255, 128, 128, 128, 128, 128, 141, 124, 248, 255, 255, 128, 128, 128, 128, 128, 128,
            1, 16, 248, 255, 255, 128, 128, 128, 128, 128, 128, 190, 36, 230, 255, 236, 255, 128, 128, 128, 128, 128, 149, 1, 255, 128, 128, 128, 128, 128, 128, 128, 128,
            1, 226, 255, 128, 128, 128, 128, 128, 128, 128, 128, 247, 192, 255, 128, 128, 128, 128, 128, 128, 128, 128, 240, 128, 255, 128, 128, 128, 128, 128, 128, 128, 128,
            1, 134, 252, 255, 255, 128, 128, 128, 128, 128, 128, 213, 62, 250, 255, 255, 128, 128, 128, 128, 128, 128, 55, 93, 255, 128, 128, 128, 128, 128, 128, 128, 128,
            128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128,
            202, 24, 213, 235, 186, 191, 220, 160, 240, 175, 255, 126, 38, 182, 232, 169, 184, 228, 174, 255, 187, 128, 61, 46, 138, 219, 151, 178, 240, 170, 255, 216, 128,
            1, 112, 230, 250, 199, 191, 247, 159, 255, 255, 128, 166, 109, 228, 252, 211, 215, 255, 174, 128, 128, 128, 39, 77, 162, 232, 172, 180, 245, 178, 255, 255, 128,
            1, 52, 220, 246, 198, 199, 249, 220, 255, 255, 128, 124, 74, 191, 243, 183, 193, 250, 221, 255, 255, 128, 24, 71, 130, 219, 154, 170, 243, 182, 255, 255, 128,
            1, 182, 225, 249, 219, 240, 255, 224, 128, 128, 128, 149, 150, 226, 252, 216, 205, 255, 171, 128, 128, 128, 28, 108, 170, 242, 183, 194, 254, 223, 255, 255, 128,
            1, 81, 230, 252, 204, 203, 255, 192, 128, 128, 128, 123, 102, 209, 247, 188, 196, 255, 233, 128, 128, 128, 20, 95, 153, 243, 164, 173, 255, 203, 128, 128, 128,
            1, 222, 248, 255, 216, 213, 128, 128, 128, 128, 128, 168, 175, 246, 252, 235, 205, 255, 255, 128, 128, 128, 47, 116, 215, 255, 211, 212, 255, 255, 128, 128, 128,
            1, 121, 236, 253, 212, 214, 255, 255, 128, 128, 128, 141, 84, 213, 252, 201, 202, 255, 219, 128, 128, 128, 42, 80, 160, 240, 162, 185, 255, 205, 128, 128, 128,
            1, 1, 255, 128, 128, 128, 128, 128, 128, 128, 128, 244, 1, 255, 128, 128, 128, 128, 128, 128, 128, 128, 238, 1, 255, 128, 128, 128, 128, 128, 128, 128, 128
        };

        // the probability that each default above is replaced in the frame header
        private static ReadOnlySpan<byte> CoeffsUpdateProba => new byte[]
        {
            255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
            176, 246, 255, 255, 255, 255, 255, 255, 255, 255, 255, 223, 241, 252, 255, 255, 255, 255, 255, 255, 255, 255, 249, 253, 253, 255, 255, 255, 255, 255, 255, 255, 255,
            255, 244, 252, 255, 255, 255, 255, 255, 255, 255, 255, 234, 254, 254, 255, 255, 255, 255, 255, 255, 255, 255, 253, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
            255, 246, 254, 255, 255, 255, 255, 255, 255, 255, 255, 239, 253, 254, 255, 255, 255, 255, 255, 255, 255, 255, 254, 255, 254, 255, 255, 255, 255, 255, 255, 255, 255,
            255, 248, 254, 255, 255, 255, 255, 255, 255, 255, 255, 251, 255, 254, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
            255, 253, 254, 255, 255, 255, 255, 255, 255, 255, 255, 251, 254, 254, 255, 255, 255, 255, 255, 255, 255, 255, 254, 255, 254, 255, 255, 255, 255, 255, 255, 255, 255,
            255, 254, 253, 255, 254, 255, 255, 255, 255, 255, 255, 250, 255, 254, 255, 254, 255, 255, 255, 255, 255, 255, 254, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
            255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
            217, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 225, 252, 241, 253, 255, 255, 254, 255, 255, 255, 255, 234, 250, 241, 250, 253, 255, 253, 254, 255, 255, 255,
            255, 254, 255, 255, 255, 255, 255, 255, 255, 255, 255, 223, 254, 254, 255, 255, 255, 255, 255, 255, 255, 255, 238, 253, 254, 254, 255, 255, 255, 255, 255, 255, 255,
            255, 248, 254, 255, 255, 255, 255, 255, 255, 255, 255, 249, 254, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
            255, 253, 255, 255, 255, 255, 255, 255, 255, 255, 255, 247, 254, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
            255, 253, 254, 255, 255, 255, 255, 255, 255, 255, 255, 252, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
            255, 254, 254, 255, 255, 255, 255, 255, 255, 255, 255, 253, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
            255, 254, 253, 255, 255, 255, 255, 255, 255, 255, 255, 250, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 254, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
            255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
            186, 251, 250, 255, 255, 255, 255, 255, 255, 255, 255, 234, 251, 244, 254, 255, 255, 255, 255, 255, 255, 255, 251, 251, 243, 253, 254, 255, 254, 255, 255, 255, 255,
            255, 253, 254, 255, 255, 255, 255, 255, 255, 255, 255, 236, 253, 254, 255, 255, 255, 255, 255, 255, 255, 255, 251, 253, 253, 254, 254, 255, 255, 255, 255, 255, 255,
            255, 254, 254, 255, 255, 255, 255, 255, 255, 255, 255, 254, 254, 254, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
            255, 254, 255, 255, 255, 255, 255, 255, 255, 255, 255, 254, 254, 255, 255, 255, 255, 255, 255, 255, 255, 255, 254, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
            255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 254, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
            255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
            255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
            255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
            248, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 250, 254, 252, 254, 255, 255, 255, 255, 255, 255, 255, 248, 254, 249, 253, 255, 255, 255, 255, 255, 255, 255,
            255, 253, 253, 255, 255, 255, 255, 255, 255, 255, 255, 246, 253, 253, 255, 255, 255, 255, 255, 255, 255, 255, 252, 254, 251, 254, 254, 255, 255, 255, 255, 255, 255,
            255, 254, 252, 255, 255, 255, 255, 255, 255, 255, 255, 248, 254, 253, 255, 255, 255, 255, 255, 255, 255, 255, 253, 255, 254, 254, 255, 255, 255, 255, 255, 255, 255,
            255, 251, 254, 255, 255, 255, 255, 255, 255, 255, 255, 245, 251, 254, 255, 255, 255, 255, 255, 255, 255, 255, 253, 253, 254, 255, 255, 255, 255, 255, 255, 255, 255,
            255, 251, 253, 255, 255, 255, 255, 255, 255, 255, 255, 252, 253, 254, 255, 255, 255, 255, 255, 255, 255, 255, 255, 254, 255, 255, 255, 255, 255, 255, 255, 255, 255,
            255, 252, 255, 255, 255, 255, 255, 255, 255, 255, 255, 249, 255, 254, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 254, 255, 255, 255, 255, 255, 255, 255, 255,
            255, 255, 253, 255, 255, 255, 255, 255, 255, 255, 255, 250, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
            255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 254, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255
        };

        // 4x4 mode probabilities [above mode][left mode][9]
        private static ReadOnlySpan<byte> ModeProbas => new byte[]
        {
            231, 120, 48, 89, 115, 113, 120, 152, 112, 152, 179, 64, 126, 170, 118, 46, 70, 95, 175, 69, 143, 80, 85, 82, 72, 155, 103, 56, 58, 10, 171, 218, 189, 17, 13, 152, 114, 26, 17, 163, 44, 195, 21, 10, 173, 121, 24, 80, 195, 26, 62, 44, 64, 85, 144, 71, 10, 38, 171, 213, 144, 34, 26, 170, 46, 55, 19, 136, 160, 33, 206, 71, 63, 20, 8, 114, 114, 208, 12, 9, 226, 81, 40, 11, 96, 182, 84, 29, 16, 36,
            134, 183, 89, 137, 98, 101, 106, 165, 148, 72, 187, 100, 130, 157, 111, 32, 75, 80, 66, 102, 167, 99, 74, 62, 40, 234, 128, 41, 53, 9, 178, 241, 141, 26, 8, 107, 74, 43, 26, 146, 73, 166, 49, 23, 157, 65, 38, 105, 160, 51, 52, 31, 115, 128, 104, 79, 12, 27, 217, 255, 87, 17, 7, 87, 68, 71, 44, 114, 51, 15, 186, 23, 47, 41, 14, 110, 182, 183, 21, 17, 194, 66, 45, 25, 102, 197, 189, 23, 18, 22,
            88, 88, 147, 150, 42, 46, 45, 196, 205, 43, 97, 183, 117, 85, 38, 35, 179, 61, 39, 53, 200, 87, 26, 21, 43, 232, 171, 56, 34, 51, 104, 114, 102, 29, 93, 77, 39, 28, 85, 171, 58, 165, 90, 98, 64, 34, 22, 116, 206, 23, 34, 43, 166, 73, 107, 54, 32, 26, 51, 1, 81, 43, 31, 68, 25, 106, 22, 64, 171, 36, 225, 114, 34, 19, 21, 102, 132, 188, 16, 76, 124, 62, 18, 78, 95, 85, 57, 50, 48, 51,
            193, 101, 35, 159, 215, 111, 89, 46, 111, 60, 148, 31, 172, 219, 228, 21, 18, 111, 112, 113, 77, 85, 179, 255, 38, 120, 114, 40, 42, 1, 196, 245, 209, 10, 25, 109, 88, 43, 29, 140, 166, 213, 37, 43, 154, 61, 63, 30, 155, 67, 45, 68, 1, 209, 100, 80, 8, 43, 154, 1, 51, 26, 71, 142, 78, 78, 16, 255, 128, 34, 197, 171, 41, 40, 5, 102, 211, 183, 4, 1, 221, 51, 50, 17, 168, 209, 192, 23, 25, 82,
            138, 31, 36, 171, 27, 166, 38, 44, 229, 67, 87, 58, 169, 82, 115, 26, 59, 179, 63, 59, 90, 180, 59, 166, 93, 73, 154, 40, 40, 21, 116, 143, 209, 34, 39, 175, 47, 15, 16, 183, 34, 223, 49, 45, 183, 46, 17, 33, 183, 6, 98, 15, 32, 183, 57, 46, 22, 24, 128, 1, 54, 17, 37, 65, 32, 73, 115, 28, 128, 23, 128, 205, 40, 3, 9, 115, 51, 192, 18, 6, 223, 87, 37, 9, 115, 59, 77, 64, 21, 47,
            104, 55, 44, 218, 9, 54, 53, 130, 226, 64, 90, 70, 205, 40, 41, 23, 26, 57, 54, 57, 112, 184, 5, 41, 38, 166, 213, 30, 34, 26, 133, 152, 116, 10, 32, 134, 39, 19, 53, 221, 26, 114, 32, 73, 255, 31, 9, 65, 234, 2, 15, 1, 118, 73, 75, 32, 12, 51, 192, 255, 160, 43, 51, 88, 31, 35, 67, 102, 85, 55, 186, 85, 56, 21, 23, 111, 59, 205, 45, 37, 192, 55, 38, 70, 124, 73, 102, 1, 34, 98,
            125, 98, 42, 88, 104, 85, 117, 175, 82, 95, 84, 53, 89, 128, 100, 113, 101, 45, 75, 79, 123, 47, 51, 128, 81, 171, 1, 57, 17, 5, 71, 102, 57, 53, 41, 49, 38, 33, 13, 121, 57, 73, 26, 1, 85, 41, 10, 67, 138, 77, 110, 90, 47, 114, 115, 21, 2, 10, 102, 255, 166, 23, 6, 101, 29, 16, 10, 85, 128, 101, 196, 26, 57, 18, 10, 102, 102, 213, 34, 20, 43, 117, 20, 15, 36, 163, 128, 68, 1, 26,
            102, 61, 71, 37, 34, 53, 31, 243, 192, 69, 60, 71, 38, 73, 119, 28, 222, 37, 68, 45, 128, 34, 1, 47, 11, 245, 171, 62, 17, 19, 70, 146, 85, 55, 62, 70, 37, 43, 37, 154, 100, 163, 85, 160, 1, 63, 9, 92, 136, 28, 64, 32, 201, 85, 75, 15, 9, 9, 64, 255, 184, 119, 16, 86, 6, 28, 5, 64, 255, 25, 248, 1, 56, 8, 17, 132, 137, 255, 55, 116, 128, 58, 15, 20, 82, 135, 57, 26, 121, 40,
            164, 50, 31, 137, 154, 133, 25, 35, 218, 51, 103, 44, 131, 131, 123, 31, 6, 158, 86, 40, 64, 135, 148, 224, 45, 183, 128, 22, 26, 17, 131, 240, 154, 14, 1, 209, 45, 16, 21, 91, 64, 222, 7, 1, 197, 56, 21, 39, 155, 60, 138, 23, 102, 213, 83, 12, 13, 54, 192, 255, 68, 47, 28, 85, 26, 85, 85, 128, 128, 32, 146, 171, 18, 11, 7, 63, 144, 171, 4, 4, 246, 35, 27, 10, 146, 174, 171, 12, 26, 128,
            190, 80, 35, 99, 180, 80, 126, 54, 45, 85, 126, 47, 87, 176, 51, 41, 20, 32, 101, 75, 128, 139, 118, 146, 116, 128, 85, 56, 41, 15, 176, 236, 85, 37, 9, 62, 71, 30, 17, 119, 118, 255, 17, 18, 138, 101, 38, 60, 138, 55, 70, 43, 26, 142, 146, 36, 19, 30, 171, 255, 97, 27, 20, 138, 45, 61, 62, 219, 1, 81, 188, 64, 32, 41, 20, 117, 151, 142, 20, 21, 163, 112, 19, 12, 61, 195, 128, 48, 4, 24
        };

        // dequantisation factors of one segment
        private struct Quant
        {
            public int y1Dc, y1Ac, y2Dc, y2Ac, uvDc, uvAc;
        }

        // loop filter settings of one macroblock; limit 0 means unfiltered
        private struct FilterInfo
        {
            public byte limit, interior, hevThreshold;
            public bool inner;
        }

        // the frame header fields decoding needs after the header
        private struct Header
        {
            public bool updateMap, useSkip;
            public int skipProba, filterType, partitionMask;
            public byte segmentProba0, segmentProba1, segmentProba2;
        }

        // RFC 6386 boolean decoder over one partition of the chunk, in libwebp's form: range is kept minus one and the
        // value is refilled seven bytes at a time
        private struct BoolDecoder
        {
            public int pos, end, bits;
            public ulong value;
            public uint range;
            public bool eof;

            public void Init(ReadOnlySpan<byte> data, int start, int length)
            {
                pos = start;
                end = start + length;
                bits = -8;
                value = 0;
                range = 254;
                eof = false;
                Load(data);
            }

            [MethodImpl(MethodImplOptions.NoInlining)]
            public void Load(ReadOnlySpan<byte> data)
            {
                if (pos + 8 <= end)
                {
                    value = BinaryPrimitives.ReadUInt64BigEndian(data.Slice(pos)) >> 8 | value << 56;
                    pos += 7;
                    bits += 56;
                }
                else if (pos < end)
                {
                    value = data[pos++] | value << 8;
                    bits += 8;
                }
                else if (!eof)
                {
                    value <<= 8;
                    bits += 8;
                    eof = true;
                }
                else bits = 0;
            }

            public int GetBit(ReadOnlySpan<byte> data, int prob)
            {
                if (bits < 0) Load(data);
                uint split = range * (uint)prob >> 8;
                int one = (int)(split - (uint)(value >> bits)) >> 31;
                uint r = split + 1 + ((uint)one & (range - 2 * split - 1));
                value -= (ulong)(split + 1 & (uint)one) << bits;
                int shift = BitOperations.LeadingZeroCount(r) - 24;
                bits -= shift;
                range = (r << shift) - 1;
                return -one;
            }

            public int GetValue(ReadOnlySpan<byte> data, int count)
            {
                int v = 0;
                while (count-- > 0) v |= GetBit(data, 0x80) << count;
                return v;
            }

            public int GetSignedValue(ReadOnlySpan<byte> data, int count)
            {
                int v = GetValue(data, count);
                return GetBit(data, 0x80) == 1 ? -v : v;
            }
        }

        // One macroblock row of samples under the last rows of the one above, which still wait for its filter and for the
        // chroma below them. The samples above a macroblock are kept apart, as prediction reads them unfiltered.
        private unsafe struct Window
        {
            public byte* y, u, v, yTop, uTop, vTop;
            public nint ys, cs;

            // two rows of full-width u, two of v, a row of RGBA8 pixels, and the filter settings of each macroblock
            public byte* lines, pixels;
            public FilterInfo* filters;
        }

        // Decodes a VP8 key frame of the given size into rows of the layout at the pitch. alpha holds a byte per pixel, or
        // nothing for an opaque image.
        internal static unsafe void Decode(ReadOnlySpan<byte> data, int width, int height, ReadOnlySpan<byte> alpha, Span<byte> destination, int pitch, PixelLayout layout)
        {
            if (data.Length < 10) throw new ImageFormatException("WebP lossy frame header is truncated");
            uint tag = data[0] | (uint)data[1] << 8 | (uint)data[2] << 16;
            if ((tag & 1) != 0) throw new ImageFormatException("WebP lossy frame is not a key frame");
            if ((tag >> 1 & 7) > 3) throw new ImageFormatException($"WebP lossy profile {tag >> 1 & 7}");
            if ((tag >> 4 & 1) == 0) throw new ImageFormatException("WebP lossy frame is not displayable");
            if (data[3] != 0x9D || data[4] != 0x01 || data[5] != 0x2A) throw new ImageFormatException("WebP lossy start code is missing");
            int w = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(6)) & 0x3FFF, h = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(8)) & 0x3FFF;
            if (w != width || h != height) throw new ImageFormatException($"WebP lossy image is {w}x{h} inside a {width}x{height} frame");
            int part0 = (int)(tag >> 5);
            if (part0 > data.Length - 10) throw new ImageFormatException("WebP lossy first partition is longer than the chunk");

            int mbw = (width + 15) >> 4, mbh = (height + 15) >> 4;
            int ys = mbw * 16 + 2 * Margin, cs = mbw * 8 + 2 * Margin;
            byte[] probas = ArrayPool<byte>.Shared.Rent(ProbaCount);
            byte[] samples = ArrayPool<byte>.Shared.Rent(ys * (LumaRows + 11) + cs * (2 * ChromaRows + 2));
            byte[] intraTop = ArrayPool<byte>.Shared.Rent(mbw * 4);
            byte[] nzTop = ArrayPool<byte>.Shared.Rent(mbw * 9);
            fixed (byte* start = samples, proba = probas, nzRow = nzTop)
            try
            {
                Span<BoolDecoder> parts = stackalloc BoolDecoder[9];
                Span<Quant> quants = stackalloc Quant[4];
                Span<FilterInfo> strengths = stackalloc FilterInfo[8];
                ref BoolDecoder br = ref parts[8];
                br.Init(data, 10, part0);
                Header hdr = ReadHeader(data, ref br, parts, 10 + part0, quants, strengths, probas);

                Array.Clear(intraTop, 0, mbw * 4);
                Array.Clear(nzTop, 0, mbw * 9);

                Span<byte> intraLeft = stackalloc byte[4];
                byte* nzLeft = stackalloc byte[9];
                Span<byte> modes = stackalloc byte[16];
                byte* codes = stackalloc byte[24];
                short* coeffs = stackalloc short[400];

                // samples above the picture are 127, those left of it 129
                Window window = Layout(start, ys, cs);
                new Span<byte>(window.yTop - Margin, ys + 2 * cs).Fill(127);
                for (int mby = 0; mby < mbh; mby++)
                {
                    ref BoolDecoder tokens = ref parts[mby & hdr.partitionMask];
                    intraLeft.Clear();
                    new Span<byte>(nzLeft, 9).Clear();
                    for (int y = 0; y < 16; y++) window.y[(LumaKept + y) * ys - 1] = 129;
                    for (int y = 0; y < 8; y++) window.u[(ChromaKept + y) * cs - 1] = window.v[(ChromaKept + y) * cs - 1] = 129;
                    for (int mbx = 0; mbx < mbw; mbx++)
                    {
                        // modes, from the first partition
                        int segment = 0;
                        if (hdr.updateMap)
                            segment = br.GetBit(data, hdr.segmentProba0) == 0 ? br.GetBit(data, hdr.segmentProba1) : br.GetBit(data, hdr.segmentProba2) + 2;
                        bool skip = hdr.useSkip && br.GetBit(data, hdr.skipProba) == 1;
                        bool i4x4 = br.GetBit(data, 145) == 0;
                        Span<byte> top = intraTop.AsSpan(mbx * 4, 4);
                        if (!i4x4)
                        {
                            int ymode = br.GetBit(data, 156) == 1 ? (br.GetBit(data, 128) == 1 ? TmPred : HePred) : (br.GetBit(data, 163) == 1 ? VePred : DcPred);
                            modes[0] = (byte)ymode;
                            top.Fill((byte)ymode);
                            intraLeft.Fill((byte)ymode);
                        }
                        else ReadModes(data, ref br, top, intraLeft, modes);
                        int uvMode = br.GetBit(data, 142) == 0 ? DcPred : br.GetBit(data, 114) == 0 ? VePred : br.GetBit(data, 183) == 1 ? TmPred : HePred;

                        // coefficients, from this row's token partition
                        byte* nzAbove = nzRow + mbx * 9;
                        bool nonZero = false;
                        if (!skip) nonZero = ReadResiduals(data, ref tokens, proba, quants[segment], i4x4, nzAbove, nzLeft, coeffs, codes);
                        else
                        {
                            *(ulong*)nzAbove = *(ulong*)nzLeft = 0;
                            if (!i4x4) nzAbove[8] = nzLeft[8] = 0;
                        }
                        if (tokens.eof) throw new ImageFormatException("WebP lossy token partition ends early");
                        if (hdr.filterType > 0)
                        {
                            FilterInfo f = strengths[segment * 2 + (i4x4 ? 1 : 0)];
                            f.inner |= nonZero;
                            window.filters[mbx] = f;
                        }
                        Reconstruct(window, mbx, mby, mbw, i4x4, modes, uvMode, coeffs, codes, nonZero);
                    }
                    if (br.eof) throw new ImageFormatException("WebP lossy first partition ends early");

                    // keep the last rows, unfiltered for prediction and then filtered for the next macroblock row
                    Copy(window.y + (LumaRows - 1) * ys, window.yTop, mbw * 16);
                    Copy(window.u + (ChromaRows - 1) * cs, window.uTop, mbw * 8);
                    Copy(window.v + (ChromaRows - 1) * cs, window.vTop, mbw * 8);
                    window.yTop[-1] = window.uTop[-1] = window.vTop[-1] = 129;
                    if (hdr.filterType > 0) FilterRow(window, mby > 0, hdr.filterType == 1, mbw);
                    WriteRows(window, mby, mby == mbh - 1, width, height, alpha, destination, pitch, layout);
                    Copy(window.y + 16 * ys, window.y, LumaKept * ys - Margin);
                    Copy(window.u + 8 * cs, window.u, ChromaKept * cs - Margin);
                    Copy(window.v + 8 * cs, window.v, ChromaKept * cs - Margin);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(probas);
                ArrayPool<byte>.Shared.Return(samples);
                ArrayPool<byte>.Shared.Return(intraTop);
                ArrayPool<byte>.Shared.Return(nzTop);
            }
        }

        private static unsafe Window Layout(byte* start, int ys, int cs)
        {
            Window w = default;
            w.ys = ys;
            w.cs = cs;
            w.y = start + Margin;
            w.u = w.y + LumaRows * ys;
            w.v = w.u + ChromaRows * cs;
            w.yTop = w.v + ChromaRows * cs;
            w.uTop = w.yTop + ys;
            w.vTop = w.uTop + cs;
            w.lines = w.vTop + cs;
            w.pixels = w.lines + 4 * ys;
            w.filters = (FilterInfo*)(w.pixels + 4 * ys);
            return w;
        }

        private static unsafe void Copy(byte* from, byte* to, int count) => new ReadOnlySpan<byte>(from, count).CopyTo(new Span<byte>(to, count));

        #region frame header
        // Segment, filter, partition, quantiser and probability headers, in stream order.
        private static Header ReadHeader(ReadOnlySpan<byte> data, ref BoolDecoder br, Span<BoolDecoder> parts, int partsAt, Span<Quant> quants,
            Span<FilterInfo> strengths, byte[] probas)
        {
            Header hdr = default;
            br.GetValue(data, 2);

            // segments
            bool useSegment = br.GetBit(data, 0x80) == 1, absoluteDelta = true;
            Span<int> segmentQ = stackalloc int[4];
            Span<int> segmentLevel = stackalloc int[4];
            hdr.segmentProba0 = hdr.segmentProba1 = hdr.segmentProba2 = 255;
            if (useSegment)
            {
                hdr.updateMap = br.GetBit(data, 0x80) == 1;
                if (br.GetBit(data, 0x80) == 1)
                {
                    absoluteDelta = br.GetBit(data, 0x80) == 1;
                    for (int s = 0; s < 4; s++) segmentQ[s] = br.GetBit(data, 0x80) == 1 ? br.GetSignedValue(data, 7) : 0;
                    for (int s = 0; s < 4; s++) segmentLevel[s] = br.GetBit(data, 0x80) == 1 ? br.GetSignedValue(data, 6) : 0;
                }
                if (hdr.updateMap)
                {
                    hdr.segmentProba0 = (byte)(br.GetBit(data, 0x80) == 1 ? br.GetValue(data, 8) : 255);
                    hdr.segmentProba1 = (byte)(br.GetBit(data, 0x80) == 1 ? br.GetValue(data, 8) : 255);
                    hdr.segmentProba2 = (byte)(br.GetBit(data, 0x80) == 1 ? br.GetValue(data, 8) : 255);
                }
            }
            if (br.eof) throw new ImageFormatException("WebP lossy segment header is truncated");

            // loop filter
            bool simple = br.GetBit(data, 0x80) == 1;
            int level = br.GetValue(data, 6), sharpness = br.GetValue(data, 3);
            int refDelta = 0, modeDelta = 0;
            bool useDelta = br.GetBit(data, 0x80) == 1;
            if (useDelta && br.GetBit(data, 0x80) == 1)
            {
                for (int i = 0; i < 4; i++)
                    if (br.GetBit(data, 0x80) == 1)
                    {
                        int v = br.GetSignedValue(data, 6);
                        if (i == 0) refDelta = v;
                    }
                for (int i = 0; i < 4; i++)
                    if (br.GetBit(data, 0x80) == 1)
                    {
                        int v = br.GetSignedValue(data, 6);
                        if (i == 0) modeDelta = v;
                    }
            }
            hdr.filterType = level == 0 ? 0 : simple ? 1 : 2;
            if (br.eof) throw new ImageFormatException("WebP lossy filter header is truncated");

            // token partitions
            int last = (1 << br.GetValue(data, 2)) - 1;
            hdr.partitionMask = last;
            int sizesAt = partsAt, at = partsAt + 3 * last, left = data.Length - at;
            if (left < 0) throw new ImageFormatException("WebP lossy partition sizes are truncated");
            for (int p = 0; p < last; p++)
            {
                int size = data[sizesAt + p * 3] | data[sizesAt + p * 3 + 1] << 8 | data[sizesAt + p * 3 + 2] << 16;
                if (size > left) size = left;
                parts[p].Init(data, at, size);
                at += size;
                left -= size;
            }
            if (left <= 0) throw new ImageFormatException("WebP lossy last token partition is empty");
            parts[last].Init(data, at, left);

            // quantisers
            int baseQ = br.GetValue(data, 7);
            int dqY1Dc = br.GetBit(data, 0x80) == 1 ? br.GetSignedValue(data, 4) : 0;
            int dqY2Dc = br.GetBit(data, 0x80) == 1 ? br.GetSignedValue(data, 4) : 0;
            int dqY2Ac = br.GetBit(data, 0x80) == 1 ? br.GetSignedValue(data, 4) : 0;
            int dqUvDc = br.GetBit(data, 0x80) == 1 ? br.GetSignedValue(data, 4) : 0;
            int dqUvAc = br.GetBit(data, 0x80) == 1 ? br.GetSignedValue(data, 4) : 0;
            for (int s = 0; s < 4; s++)
            {
                int q = useSegment ? segmentQ[s] + (absoluteDelta ? 0 : baseQ) : baseQ;
                ref Quant m = ref quants[s];
                m.y1Dc = DcTable[Clip(q + dqY1Dc, 127)];
                m.y1Ac = AcTable[Clip(q, 127)];
                m.y2Dc = DcTable[Clip(q + dqY2Dc, 127)] * 2;
                m.y2Ac = Math.Max(AcTable[Clip(q + dqY2Ac, 127)] * 101581 >> 16, 8);
                m.uvDc = DcTable[Clip(q + dqUvDc, 117)];
                m.uvAc = AcTable[Clip(q + dqUvAc, 127)];
            }

            // filter strength per segment and per 16x16 / 4x4 macroblock
            for (int s = 0; s < 4; s++)
            {
                int baseLevel = useSegment ? segmentLevel[s] + (absoluteDelta ? 0 : level) : level;
                for (int i4x4 = 0; i4x4 <= 1; i4x4++)
                {
                    int l = baseLevel;
                    if (useDelta)
                    {
                        l += refDelta;
                        if (i4x4 == 1) l += modeDelta;
                    }
                    l = Clip(l, 63);
                    FilterInfo f = default;
                    if (l > 0)
                    {
                        int interior = l;
                        if (sharpness > 0)
                        {
                            interior >>= sharpness > 4 ? 2 : 1;
                            if (interior > 9 - sharpness) interior = 9 - sharpness;
                        }
                        if (interior < 1) interior = 1;
                        f.interior = (byte)interior;
                        f.limit = (byte)(2 * l + interior);
                        f.hevThreshold = (byte)(l >= 40 ? 2 : l >= 15 ? 1 : 0);
                    }
                    f.inner = i4x4 == 1;
                    strengths[s * 2 + i4x4] = f;
                }
            }

            // coefficient probabilities and the skip flag
            br.GetBit(data, 0x80);
            ReadOnlySpan<byte> update = CoeffsUpdateProba, defaults = CoeffsProba0;
            for (int i = 0; i < ProbaCount; i++)
                probas[i] = (byte)(br.GetBit(data, update[i]) == 1 ? br.GetValue(data, 8) : defaults[i]);
            hdr.useSkip = br.GetBit(data, 0x80) == 1;
            if (hdr.useSkip) hdr.skipProba = br.GetValue(data, 8);
            return hdr;
        }

        private static int Clip(int v, int max) => v < 0 ? 0 : v > max ? max : v;
        #endregion

        #region modes and coefficients
        // Reads the 16 modes of a macroblock predicted in 4x4 blocks.
        private static void ReadModes(ReadOnlySpan<byte> data, ref BoolDecoder br, Span<byte> top, Span<byte> left, Span<byte> modes)
        {
            ref byte probas = ref MemoryMarshal.GetReference(ModeProbas);
            ref sbyte tree = ref MemoryMarshal.GetReference(ModeTree);
            TokenReader r = new TokenReader(br);
            for (int n = 0; n < 16; n++)
            {
                ref byte above = ref top[n & 3], before = ref left[n >> 2];
                ref byte prob = ref Unsafe.Add(ref probas, (above * 10 + before) * 9);
                int i = 0;
                do
                {
                    if (r.IsOne(ref br, data, Unsafe.Add(ref prob, i)))
                    {
                        r.One();
                        i = Unsafe.Add(ref tree, 2 * i + 1);
                    }
                    else
                    {
                        r.Zero();
                        i = Unsafe.Add(ref tree, 2 * i);
                    }
                }
                while (i > 0);
                modes[n] = above = before = (byte)-i;
            }
            r.Keep(ref br);
        }

        // A boolean decoder held in registers. A caller branches on IsOne, then takes that side of the split.
        private struct TokenReader
        {
            public ulong value;
            public int bits;
            public uint range, split;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public TokenReader(in BoolDecoder br)
            {
                value = br.value;
                bits = br.bits;
                range = br.range;
                split = 0;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Keep(ref BoolDecoder br)
            {
                br.value = value;
                br.bits = bits;
                br.range = range;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public bool IsOne(ref BoolDecoder br, ReadOnlySpan<byte> data, uint prob)
            {
                if (bits < 0) Load(ref br, data);
                split = range * prob >> 8;
                return (uint)(value >> bits) > split;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private void Load(ref BoolDecoder br, ReadOnlySpan<byte> data)
            {
                br.value = value;
                br.bits = bits;
                br.Load(data);
                value = br.value;
                bits = br.bits;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Zero()
            {
                uint r = split + 1;
                int shift = BitOperations.LeadingZeroCount(r) - 24;
                range = (r << shift) - 1;
                bits -= shift;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void One()
            {
                value -= (ulong)(split + 1) << bits;
                uint r = range - split;
                int shift = BitOperations.LeadingZeroCount(r) - 24;
                range = (r << shift) - 1;
                bits -= shift;
            }

            // A bit as a number, without a branch on it.
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public int GetBit(ref BoolDecoder br, ReadOnlySpan<byte> data, uint prob)
            {
                if (bits < 0) Load(ref br, data);
                uint s = range * prob >> 8;
                int one = (int)(s - (uint)(value >> bits)) >> 31;
                uint r = s + 1 + ((uint)one & (range - 2 * s - 1));
                value -= (ulong)(s + 1 & (uint)one) << bits;
                int shift = BitOperations.LeadingZeroCount(r) - 24;
                range = (r << shift) - 1;
                bits -= shift;
                return -one;
            }

            // v or -v by an even-odds bit, which always shifts by one.
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public int Signed(ref BoolDecoder br, ReadOnlySpan<byte> data, int v)
            {
                if (bits < 0) Load(ref br, data);
                uint s = range >> 1;
                int one = (int)(s - (uint)(value >> bits)) >> 31;
                value -= (ulong)(s + 1 & (uint)one) << bits;
                range = range + (uint)one | 1;
                bits--;
                return (v ^ one) - one;
            }
        }

        // Reads one macroblock's coefficients, dequantised, the Y2 block's first and then the 24 others. Records per block
        // whether it needs a full transform (2), the DC only (1) or nothing (0); true when any block is non-zero.
        private static unsafe bool ReadResiduals(ReadOnlySpan<byte> data, ref BoolDecoder br, byte* probas, in Quant q, bool i4x4, byte* nzAbove, byte* nzLeft, short* coeffs,
            byte* codes)
        {
            new Span<short>(coeffs, 400).Clear();
            byte* tree = probas + (i4x4 ? TypeI4 : TypeY2) * TypeSize;
            int first = 0, dcq = i4x4 ? q.y1Dc : q.y2Dc, acq = i4x4 ? q.y1Ac : q.y2Ac, any = 0;
            for (int b = i4x4 ? 1 : 0; b < 25; b++)
            {
                if (b == 17)
                {
                    tree = probas + TypeChroma * TypeSize;
                    first = 0;
                    dcq = q.uvDc;
                    acq = q.uvAc;
                }
                byte* above = nzAbove + AboveAt[b], left = nzLeft + LeftAt[b];
                short* block = coeffs + b * 16;
                int n = first;
                byte* p = tree + Bands[first] + (*above + *left) * 11;
                if (br.GetBit(data, p[0]) != 0) n = ReadTokens(data, ref br, tree, p, first, dcq, acq, block);
                *above = *left = (byte)(n > first ? 1 : 0);
                if (b == 0)
                {
                    if (n > 1) InverseWht(coeffs, coeffs + 16);
                    else
                    {
                        short dc = (short)((coeffs[0] + 3) >> 3);
                        for (int i = 16; i < 272; i += 16) coeffs[i] = dc;
                    }
                    tree = probas + TypeI16Ac * TypeSize;
                    first = 1;
                    dcq = q.y1Dc;
                    acq = q.y1Ac;
                    continue;
                }
                int code = n > 1 ? 2 : block[0] != 0 ? 1 : 0;
                codes[b - 1] = (byte)code;
                any |= code;
            }
            return any != 0;
        }

        // Reads the tokens of a block that is not empty, from position n, into dequantised coefficients; returns one past the
        // last non-zero. p is the position's probabilities.
        private static unsafe int ReadTokens(ReadOnlySpan<byte> data, ref BoolDecoder br, byte* tree, byte* p, int n, int dcq, int acq, short* block)
        {
            ref byte bands = ref MemoryMarshal.GetReference(Bands), zigzag = ref MemoryMarshal.GetReference(Zigzag);
            TokenReader r = new TokenReader(br);
            while (true)
            {
                while (!r.IsOne(ref br, data, p[1]))
                {
                    r.Zero();
                    if (++n == 16) goto done;
                    p = tree + Unsafe.Add(ref bands, n);
                }
                r.One();
                int v = 1;
                if (!r.IsOne(ref br, data, p[2]))
                {
                    r.Zero();
                    p = tree + Unsafe.Add(ref bands, n + 1) + 11;
                }
                else
                {
                    // the token tree past ONE, then the extra bits
                    r.One();
                    if (!r.IsOne(ref br, data, p[3]))
                    {
                        r.Zero();
                        v = 2;
                        if (r.IsOne(ref br, data, p[4]))
                        {
                            r.One();
                            v = 3 + r.GetBit(ref br, data, p[5]);
                        }
                        else r.Zero();
                    }
                    else
                    {
                        r.One();
                        if (!r.IsOne(ref br, data, p[6]))
                        {
                            r.Zero();
                            if (!r.IsOne(ref br, data, p[7]))
                            {
                                r.Zero();
                                v = 5 + r.GetBit(ref br, data, 159);
                            }
                            else
                            {
                                r.One();
                                v = 7 + 2 * r.GetBit(ref br, data, 165);
                                v += r.GetBit(ref br, data, 145);
                            }
                        }
                        else
                        {
                            r.One();
                            int high = r.GetBit(ref br, data, p[8]);
                            int cat = 2 * high + r.GetBit(ref br, data, p[9 + high]);
                            v = 0;
                            for (int i = CatStarts[cat]; i < CatStarts[cat + 1]; i++) v += v + r.GetBit(ref br, data, CatProbas[i]);
                            v += 3 + (8 << cat);
                        }
                    }
                    p = tree + Unsafe.Add(ref bands, n + 1) + 22;
                }
                block[Unsafe.Add(ref zigzag, n)] = (short)(r.Signed(ref br, data, v) * (n > 0 ? acq : dcq));
                if (++n == 16) goto done;
                if (!r.IsOne(ref br, data, p[0])) break;
                r.One();
            }
            r.Zero();
        done:
            r.Keep(ref br);
            return n;
        }

        // Inverse Walsh-Hadamard of the Y2 block into the DC of each of the 16 luma blocks.
        private static unsafe void InverseWht(short* input, short* coeffs)
        {
            Span<int> tmp = stackalloc int[16];
            for (int i = 0; i < 4; i++)
            {
                int a0 = input[i] + input[12 + i], a1 = input[4 + i] + input[8 + i];
                int a2 = input[4 + i] - input[8 + i], a3 = input[i] - input[12 + i];
                tmp[i] = a0 + a1;
                tmp[8 + i] = a0 - a1;
                tmp[4 + i] = a3 + a2;
                tmp[12 + i] = a3 - a2;
            }
            for (int i = 0; i < 4; i++)
            {
                int dc = tmp[i * 4] + 3;
                int a0 = dc + tmp[i * 4 + 3], a1 = tmp[i * 4 + 1] + tmp[i * 4 + 2];
                int a2 = tmp[i * 4 + 1] - tmp[i * 4 + 2], a3 = dc - tmp[i * 4 + 3];
                coeffs[i * 64] = (short)((a0 + a1) >> 3);
                coeffs[i * 64 + 16] = (short)((a3 + a2) >> 3);
                coeffs[i * 64 + 32] = (short)((a0 - a1) >> 3);
                coeffs[i * 64 + 48] = (short)((a3 - a2) >> 3);
            }
        }
        #endregion

        #region reconstruction
        // Predicts one macroblock into the window and adds its residuals.
        private static unsafe void Reconstruct(in Window w, int mbx, int mby, int mbw, bool i4x4, ReadOnlySpan<byte> modes, int uvMode, short* coeffs, byte* codes, bool nonZero)
        {
            nint ys = w.ys, cs = w.cs;
            byte* y = w.y + LumaKept * ys + mbx * 16, top = w.yTop + mbx * 16;
            if (i4x4)
            {
                // the samples above and right of the macroblock, repeated beside rows 3, 7 and 11 for the right column of blocks
                if (mby > 0 && mbx == mbw - 1) *(uint*)(top + 16) = top[15] * 0x01010101u;
                for (int r = 3; r < 15; r += 4) *(uint*)(y + r * ys + 16) = *(uint*)(top + 16);
                for (int n = 0; n < 16; n++)
                {
                    byte* at = y + (n >> 2) * 4 * ys + (n & 3) * 4;
                    Vector128<byte> block = Predict4(n < 4 ? top + n * 4 : at - ys, at, ys, modes[n]);
                    if (nonZero && codes[n] != 0) block = AddResidual(block, coeffs + 16 + n * 16, codes[n]);
                    StoreBlock(block, at, ys);
                }
            }
            else
            {
                Predict(top, y, ys, EdgeMode(mbx, mby, modes[0]), 16);
                if (nonZero)
                    for (int n = 0; n < 16; n++) AddResidual(coeffs + 16 + n * 16, codes[n], y + (n >> 2) * 4 * ys + (n & 3) * 4, ys);
            }

            byte* u = w.u + ChromaKept * cs + mbx * 8, v = w.v + ChromaKept * cs + mbx * 8;
            int chromaMode = EdgeMode(mbx, mby, uvMode);
            Predict(w.uTop + mbx * 8, u, cs, chromaMode, 8);
            Predict(w.vTop + mbx * 8, v, cs, chromaMode, 8);
            if (!nonZero) return;
            for (int n = 0; n < 4; n++)
            {
                nint at = (n >> 1) * 4 * cs + (n & 1) * 4;
                AddResidual(coeffs + 272 + n * 16, codes[16 + n], u + at, cs);
                AddResidual(coeffs + 336 + n * 16, codes[20 + n], v + at, cs);
            }
        }

        // DC prediction without the samples the frame's top or left edge lacks.
        private static int EdgeMode(int mbx, int mby, int mode)
        {
            if (mode != DcPred) return mode;
            if (mbx == 0) return mby == 0 ? DcNoTopLeft : DcNoLeft;
            return mby == 0 ? DcNoTop : DcPred;
        }

        // 16x16 luma or 8x8 chroma prediction.
        private static unsafe void Predict(byte* top, byte* at, nint stride, int mode, int size)
        {
            Vector128<byte> above = Vector128.Load(top);
            switch (mode)
            {
                case VePred:
                    for (int y = 0; y < size; y++) StoreRow(above, at + y * stride, size);
                    break;
                case HePred:
                    for (int y = 0; y < size; y++) StoreRow(Vector128.Create(at[y * stride - 1]), at + y * stride, size);
                    break;
                case TmPred:
                    for (int y = 0; y < size; y++) StoreRow(AddClamped(above, at[y * stride - 1] - top[-1]), at + y * stride, size);
                    break;
                default:
                    int sum = 0, shift = size == 16 ? 4 : 3;
                    if (mode == DcPred || mode == DcNoLeft) sum = Vector128.Sum(Vector128.WidenLower(above) + (size == 16 ? Vector128.WidenUpper(above) : Vector128<ushort>.Zero));
                    if (mode == DcPred || mode == DcNoTop)
                        for (int i = 0; i < size; i++) sum += at[i * stride - 1];
                    int value = mode == DcPred ? (sum + size) >> (shift + 1) : mode == DcNoTopLeft ? 0x80 : (sum + (size >> 1)) >> shift;
                    for (int y = 0; y < size; y++) StoreRow(Vector128.Create((byte)value), at + y * stride, size);
                    break;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static unsafe void StoreRow(Vector128<byte> row, byte* at, int size)
        {
            if (size == 16) row.Store(at);
            else *(ulong*)at = row.AsUInt64().ToScalar();
        }

        // 4x4 luma prediction from the row above (with four top-right samples) and the column to the left, as four rows.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static unsafe Vector128<byte> Predict4(byte* top, byte* at, nint stride, int mode)
        {
            uint i = at[-1], j = at[stride - 1], k = at[2 * stride - 1], l = at[3 * stride - 1];
            if (mode == DcPred) return Vector128.Create((byte)((top[0] + top[1] + top[2] + top[3] + i + j + k + l + 4) >> 3));
            if (mode == TmPred)
            {
                Vector128<short> above = Vector128.WidenLower(Vector128.CreateScalarUnsafe(*(uint*)top).AsByte()).AsInt16() - Vector128.Create((short)top[-1]);
                above = Vector128.Create(above.GetLower(), above.GetLower());
                const ulong Four = 0x0001000100010001;
                return PackUnsigned(above + Vector128.Create(i * Four, j * Four).AsInt16(), above + Vector128.Create(k * Four, l * Four).AsInt16());
            }

            // left column upwards, corner, row above, with both ends repeated: L L K J I X A B C D E F G H H
            ulong row = *(ulong*)top;
            Vector128<byte> edge = Vector128.Create(l * 0x0101 | k << 16 | j << 24 | (ulong)i << 32 | (ulong)top[-1] << 40 | row << 48, row >> 16 | row >> 56 << 48).AsByte();
            Vector128<byte> before = Vector128.Shuffle(edge, Vector128.Create((byte)0, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14));
            Vector128<byte> after = Vector128.Shuffle(edge, Vector128.Create((byte)1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 15));
            Vector128<byte> two = Average(edge, after), three = Average(edge, Average(before, after) - ((before ^ after) & Vector128<byte>.One));
            ref byte pick = ref Unsafe.Add(ref MemoryMarshal.GetReference(DirectionalPicks), (mode - VePred) * 32);
            return Pick(three, Vector128.LoadUnsafe(ref pick)) | Pick(two, Vector128.LoadUnsafe(ref pick, 16));
        }

        // Each sample of a directional 4x4 mode, by row: its place among the three-tap averages of the edge, then among the
        // two-tap ones.
        private static ReadOnlySpan<byte> DirectionalPicks => new byte[]
        {
            6, 7, 8, 9, 6, 7, 8, 9, 6, 7, 8, 9, 6, 7, 8, 9, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
            4, 4, 4, 4, 3, 3, 3, 3, 2, 2, 2, 2, 1, 1, 1, 1, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
            5, 6, 7, 8, 4, 5, 6, 7, 3, 4, 5, 6, 2, 3, 4, 5, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
            255, 255, 255, 255, 5, 6, 7, 8, 4, 255, 255, 255, 3, 5, 6, 7, 5, 6, 7, 8, 255, 255, 255, 255, 255, 5, 6, 7, 255, 255, 255, 255,
            7, 8, 9, 10, 8, 9, 10, 11, 9, 10, 11, 12, 10, 11, 12, 13, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
            255, 255, 255, 255, 7, 8, 9, 10, 255, 255, 255, 11, 8, 9, 10, 12, 6, 7, 8, 9, 255, 255, 255, 255, 7, 8, 9, 255, 255, 255, 255, 255,
            255, 5, 6, 7, 255, 4, 255, 5, 255, 3, 255, 4, 255, 2, 255, 3, 4, 255, 255, 255, 3, 255, 4, 255, 2, 255, 3, 255, 1, 255, 2, 255,
            255, 3, 255, 2, 255, 2, 255, 1, 255, 1, 255, 255, 255, 255, 255, 255, 3, 255, 2, 255, 2, 255, 1, 255, 1, 255, 0, 0, 0, 0, 0, 0
        };

        // Adds one block's residual to the prediction under it.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static unsafe void AddResidual(short* input, int code, byte* at, nint stride)
        {
            if (code == 0) return;
            Vector128<byte> block = Vector128.Create(*(uint*)at, *(uint*)(at + stride), *(uint*)(at + 2 * stride), *(uint*)(at + 3 * stride)).AsByte();
            StoreBlock(AddResidual(block, input, code), at, stride);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static unsafe void StoreBlock(Vector128<byte> block, byte* at, nint stride)
        {
            *(uint*)at = block.AsUInt32().ToScalar();
            *(uint*)(at + stride) = block.AsUInt32().GetElement(1);
            *(uint*)(at + 2 * stride) = block.AsUInt32().GetElement(2);
            *(uint*)(at + 3 * stride) = block.AsUInt32().GetElement(3);
        }

        // Adds the inverse DCT of a block, or of its DC alone, to four rows of four samples.
        private static unsafe Vector128<byte> AddResidual(Vector128<byte> block, short* input, int code)
        {
            if (code == 1) return AddClamped(block, (input[0] + 4) >> 3);
            Vector128<short> top = Vector128.Load(input), bottom = Vector128.Load(input + 8);
            Vector128<int> r0 = Vector128.WidenLower(top), r1 = Vector128.WidenUpper(top), r2 = Vector128.WidenLower(bottom), r3 = Vector128.WidenUpper(bottom);
            Butterfly(ref r0, ref r1, ref r2, ref r3);
            Transpose(ref r0, ref r1, ref r2, ref r3);
            r0 += Vector128.Create(4);
            Butterfly(ref r0, ref r1, ref r2, ref r3);
            Transpose(ref r0, ref r1, ref r2, ref r3);
            Vector128<short> low = PackSigned(Vector128.ShiftRightArithmetic(r0, 3), Vector128.ShiftRightArithmetic(r1, 3));
            Vector128<short> high = PackSigned(Vector128.ShiftRightArithmetic(r2, 3), Vector128.ShiftRightArithmetic(r3, 3));
            return PackUnsigned(AddSaturate(Vector128.WidenLower(block).AsInt16(), low), AddSaturate(Vector128.WidenUpper(block).AsInt16(), high));
        }

        // One pass of the inverse DCT down four columns.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void Butterfly(ref Vector128<int> r0, ref Vector128<int> r1, ref Vector128<int> r2, ref Vector128<int> r3)
        {
            Vector128<int> k1 = Vector128.Create(20091), k2 = Vector128.Create(35468);
            Vector128<int> a = r0 + r2, b = r0 - r2;
            Vector128<int> c = Vector128.ShiftRightArithmetic(r1 * k2, 16) - Vector128.ShiftRightArithmetic(r3 * k1, 16) - r3;
            Vector128<int> d = Vector128.ShiftRightArithmetic(r1 * k1, 16) + r1 + Vector128.ShiftRightArithmetic(r3 * k2, 16);
            r0 = a + d;
            r1 = b + c;
            r2 = b - c;
            r3 = a - d;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void Transpose(ref Vector128<int> r0, ref Vector128<int> r1, ref Vector128<int> r2, ref Vector128<int> r3)
        {
            Vector128<int> a = ZipLow(r0, r2), b = ZipHigh(r0, r2), c = ZipLow(r1, r3), d = ZipHigh(r1, r3);
            r0 = ZipLow(a, c);
            r1 = ZipHigh(a, c);
            r2 = ZipLow(b, d);
            r3 = ZipHigh(b, d);
        }
        #endregion

        #region vector primitives
        // The low or high halves of two vectors, interleaved by element.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<T> ZipLow<T>(Vector128<T> a, Vector128<T> b) where T : unmanaged
        {
            if (Unsafe.SizeOf<T>() == 8) return Vector128.Create(a.GetLower(), b.GetLower());
            if (Unsafe.SizeOf<T>() == 4)
            {
                if (Sse2.IsSupported) return Sse2.UnpackLow(a.AsInt32(), b.AsInt32()).As<int, T>();
                return (Vector128.WidenLower(a.AsUInt32()) | Vector128.WidenLower(b.AsUInt32()) << 32).As<ulong, T>();
            }
            if (Unsafe.SizeOf<T>() == 2)
            {
                if (Sse2.IsSupported) return Sse2.UnpackLow(a.AsInt16(), b.AsInt16()).As<short, T>();
                return (Vector128.WidenLower(a.AsUInt16()) | Vector128.WidenLower(b.AsUInt16()) << 16).As<uint, T>();
            }
            if (Sse2.IsSupported) return Sse2.UnpackLow(a.AsByte(), b.AsByte()).As<byte, T>();
            return (Vector128.WidenLower(a.AsByte()) | Vector128.WidenLower(b.AsByte()) << 8).As<ushort, T>();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<T> ZipHigh<T>(Vector128<T> a, Vector128<T> b) where T : unmanaged
        {
            if (Unsafe.SizeOf<T>() == 8) return Vector128.Create(a.GetUpper(), b.GetUpper());
            if (Unsafe.SizeOf<T>() == 4)
            {
                if (Sse2.IsSupported) return Sse2.UnpackHigh(a.AsInt32(), b.AsInt32()).As<int, T>();
                return (Vector128.WidenUpper(a.AsUInt32()) | Vector128.WidenUpper(b.AsUInt32()) << 32).As<ulong, T>();
            }
            if (Unsafe.SizeOf<T>() == 2)
            {
                if (Sse2.IsSupported) return Sse2.UnpackHigh(a.AsInt16(), b.AsInt16()).As<short, T>();
                return (Vector128.WidenUpper(a.AsUInt16()) | Vector128.WidenUpper(b.AsUInt16()) << 16).As<uint, T>();
            }
            if (Sse2.IsSupported) return Sse2.UnpackHigh(a.AsByte(), b.AsByte()).As<byte, T>();
            return (Vector128.WidenUpper(a.AsByte()) | Vector128.WidenUpper(b.AsByte()) << 8).As<ushort, T>();
        }

        // Bytes of v by index, zero where the index is 255.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<byte> Pick(Vector128<byte> v, Vector128<byte> index)
        {
            if (Ssse3.IsSupported) return Ssse3.Shuffle(v, index);
            if (AdvSimd.Arm64.IsSupported) return AdvSimd.Arm64.VectorTableLookup(v, index);
            return Vector128.Shuffle(v, index);
        }

        // The mean of two bytes, rounded up.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<byte> Average(Vector128<byte> a, Vector128<byte> b)
        {
            if (Sse2.IsSupported) return Sse2.Average(a, b);
            return (a | b) - (Vector128.ShiftRightLogical((a ^ b).AsUInt16(), 1).AsByte() & Vector128.Create((byte)0x7F));
        }

        // Adds a number to every byte, clamped to 0..255.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<byte> AddClamped(Vector128<byte> v, int add)
        {
            Vector128<byte> up = Vector128.Create((byte)Math.Clamp(add, 0, 255)), down = Vector128.Create((byte)Math.Clamp(-add, 0, 255));
            Vector128<byte> raised = v + Vector128.Min(up, ~v);
            return raised - Vector128.Min(raised, down);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<short> AddSaturate(Vector128<short> a, Vector128<short> b)
        {
            if (Sse2.IsSupported) return Sse2.AddSaturate(a, b);
            if (AdvSimd.IsSupported) return AdvSimd.AddSaturate(a, b);
            return PackSigned(Vector128.WidenLower(a) + Vector128.WidenLower(b), Vector128.WidenUpper(a) + Vector128.WidenUpper(b));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<sbyte> AddSaturate(Vector128<sbyte> a, Vector128<sbyte> b)
        {
            if (Sse2.IsSupported) return Sse2.AddSaturate(a, b);
            if (AdvSimd.IsSupported) return AdvSimd.AddSaturate(a, b);
            return PackSigned(Vector128.WidenLower(a) + Vector128.WidenLower(b), Vector128.WidenUpper(a) + Vector128.WidenUpper(b));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<sbyte> SubtractSaturate(Vector128<sbyte> a, Vector128<sbyte> b)
        {
            if (Sse2.IsSupported) return Sse2.SubtractSaturate(a, b);
            if (AdvSimd.IsSupported) return AdvSimd.SubtractSaturate(a, b);
            return PackSigned(Vector128.WidenLower(a) - Vector128.WidenLower(b), Vector128.WidenUpper(a) - Vector128.WidenUpper(b));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<short> PackSigned(Vector128<int> a, Vector128<int> b)
        {
            if (Sse2.IsSupported) return Sse2.PackSignedSaturate(a, b);
            Vector128<int> low = Vector128.Create((int)short.MinValue), high = Vector128.Create((int)short.MaxValue);
            return Vector128.Narrow(Vector128.Min(Vector128.Max(a, low), high), Vector128.Min(Vector128.Max(b, low), high));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<sbyte> PackSigned(Vector128<short> a, Vector128<short> b)
        {
            if (Sse2.IsSupported) return Sse2.PackSignedSaturate(a, b);
            Vector128<short> low = Vector128.Create((short)sbyte.MinValue), high = Vector128.Create((short)sbyte.MaxValue);
            return Vector128.Narrow(Vector128.Min(Vector128.Max(a, low), high), Vector128.Min(Vector128.Max(b, low), high));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<byte> PackUnsigned(Vector128<short> a, Vector128<short> b)
        {
            if (Sse2.IsSupported) return Sse2.PackUnsignedSaturate(a, b);
            Vector128<short> low = Vector128<short>.Zero, high = Vector128.Create((short)255);
            return Vector128.Narrow(Vector128.Min(Vector128.Max(a, low), high).AsUInt16(), Vector128.Min(Vector128.Max(b, low), high).AsUInt16());
        }

        // The high halves of the 32-bit products.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<ushort> MultiplyHigh(Vector128<ushort> a, ushort k)
        {
            if (Sse2.IsSupported) return Sse2.MultiplyHigh(a, Vector128.Create(k));
            Vector128<uint> wide = Vector128.Create((uint)k);
            return Vector128.Narrow(Vector128.WidenLower(a) * wide >> 16, Vector128.WidenUpper(a) * wide >> 16);
        }
        #endregion

        #region loop filter
        // Filters a row of macroblocks from left to right: left edge, inner vertical edges, top edge, inner horizontal edges.
        // Vertical edges are filtered as rows of a transposed copy.
        private static unsafe void FilterRow(in Window w, bool below, bool simple, int mbw)
        {
            nint ys = w.ys, cs = w.cs, uv = (nint)(w.v - w.u);
            byte* columns = stackalloc byte[20 * 16];
            Vector128<byte>* rows = stackalloc Vector128<byte>[16];
            for (int mbx = 0; mbx < mbw; mbx++)
            {
                FilterInfo f = w.filters[mbx];
                if (f.limit == 0) continue;
                byte* y = w.y + LumaKept * ys + mbx * 16;
                int end = f.inner ? 16 : 4, chromaEnd = f.inner ? 8 : 4;
                if (f.inner)
                {
                    if (mbx > 0) LoadFour(y - 4, 2 * ys, ys, columns);
                    LoadEight(y, 2 * ys, ys, columns + 64);
                    LoadEight(y + 8, 2 * ys, ys, columns + 192);
                    FilterEdges(columns + 64, 16, f, mbx > 0, end, simple);
                    if (mbx > 0) StoreFour(y - 4, 2 * ys, ys, columns);
                    ToRows(columns + 64, rows);
                    ToRows(columns + 192, rows + 8);
                    for (int i = 0; i < 8; i++)
                    {
                        ZipLow(rows[i].AsUInt64(), rows[i + 8].AsUInt64()).AsByte().Store(y + 2 * i * ys);
                        ZipHigh(rows[i].AsUInt64(), rows[i + 8].AsUInt64()).AsByte().Store(y + (2 * i + 1) * ys);
                    }
                }
                else if (mbx > 0)
                {
                    LoadEight(y - 4, 2 * ys, ys, columns);
                    FilterEdges(columns + 64, 16, f, true, end, simple);
                    ToRows(columns, rows);
                    for (int i = 0; i < 8; i++) StoreHalves(rows[i], y - 4 + 2 * i * ys, ys);
                }
                FilterEdges(y, ys, f, below, end, simple);
                if (simple) continue;

                // u and v side by side, four rows from above and then their own eight
                byte* u = w.u + ChromaKept * cs + mbx * 8;
                if (mbx > 0 || f.inner)
                {
                    if (mbx > 0) LoadFour(u - 4, cs, uv, columns);
                    LoadEight(u, cs, uv, columns + 64);
                    FilterEdges(columns + 64, 16, f, mbx > 0, chromaEnd, false);
                    if (mbx > 0) StoreFour(u - 4, cs, uv, columns);
                    ToRows(columns + 64, rows + 4);
                }
                else
                    for (int i = 0; i < 8; i++) rows[i + 4] = LoadHalves(u + i * cs, uv);
                if (below)
                    for (int i = 0; i < 4; i++) rows[i] = LoadHalves(u + (i - 4) * cs, uv);
                FilterEdges((byte*)(rows + 4), 16, f, below, chromaEnd, false);
                for (int i = below ? 1 : 4; i < 12; i++) StoreHalves(rows[i], u + (i - 4) * cs, uv);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static unsafe Vector128<byte> LoadHalves(byte* low, nint high) => Vector128.Create(*(ulong*)low, *(ulong*)(low + high)).AsByte();

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static unsafe void StoreHalves(Vector128<byte> v, byte* low, nint high)
        {
            *(ulong*)low = v.AsUInt64().ToScalar();
            *(ulong*)(low + high) = v.AsUInt64().GetElement(1);
        }

        // One step of a transpose: interleaves the first half of the vectors with the second.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void Weave(ref Vector128<byte> a, ref Vector128<byte> b, ref Vector128<byte> c, ref Vector128<byte> d)
        {
            Vector128<byte> t0 = ZipLow(a, c), t1 = ZipHigh(a, c), t2 = ZipLow(b, d), t3 = ZipHigh(b, d);
            a = t0;
            b = t1;
            c = t2;
            d = t3;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void Weave(ref Vector128<byte> a, ref Vector128<byte> b, ref Vector128<byte> c, ref Vector128<byte> d, ref Vector128<byte> e, ref Vector128<byte> f,
            ref Vector128<byte> g, ref Vector128<byte> h)
        {
            Vector128<byte> t0 = ZipLow(a, e), t1 = ZipHigh(a, e), t2 = ZipLow(b, f), t3 = ZipHigh(b, f), t4 = ZipLow(c, g), t5 = ZipHigh(c, g), t6 = ZipLow(d, h), t7 = ZipHigh(d, h);
            a = t0;
            b = t1;
            c = t2;
            d = t3;
            e = t4;
            f = t5;
            g = t6;
            h = t7;
        }

        // Eight columns of 16 rows as eight vectors. Even rows are step apart, and each odd row lies pair after the one before.
        private static unsafe void LoadEight(byte* s, nint step, nint pair, byte* columns)
        {
            Vector128<byte> a = LoadHalves(s, pair), b = LoadHalves(s + step, pair), c = LoadHalves(s + 2 * step, pair), d = LoadHalves(s + 3 * step, pair);
            Vector128<byte> e = LoadHalves(s + 4 * step, pair), f = LoadHalves(s + 5 * step, pair), g = LoadHalves(s + 6 * step, pair), h = LoadHalves(s + 7 * step, pair);
            Weave(ref a, ref b, ref c, ref d, ref e, ref f, ref g, ref h);
            Weave(ref a, ref b, ref c, ref d, ref e, ref f, ref g, ref h);
            Weave(ref a, ref b, ref c, ref d, ref e, ref f, ref g, ref h);
            Weave(ref a, ref b, ref c, ref d, ref e, ref f, ref g, ref h);
            a.Store(columns);
            b.Store(columns + 16);
            c.Store(columns + 32);
            d.Store(columns + 48);
            e.Store(columns + 64);
            f.Store(columns + 80);
            g.Store(columns + 96);
            h.Store(columns + 112);
        }

        // The inverse of LoadEight: each vector holds an even row and the odd row paired with it.
        private static unsafe void ToRows(byte* columns, Vector128<byte>* rows)
        {
            Vector128<byte> a = Vector128.Load(columns), b = Vector128.Load(columns + 16), c = Vector128.Load(columns + 32), d = Vector128.Load(columns + 48);
            Vector128<byte> e = Vector128.Load(columns + 64), f = Vector128.Load(columns + 80), g = Vector128.Load(columns + 96), h = Vector128.Load(columns + 112);
            Weave(ref a, ref b, ref c, ref d, ref e, ref f, ref g, ref h);
            Weave(ref a, ref b, ref c, ref d, ref e, ref f, ref g, ref h);
            Weave(ref a, ref b, ref c, ref d, ref e, ref f, ref g, ref h);
            rows[0] = a;
            rows[1] = b;
            rows[2] = c;
            rows[3] = d;
            rows[4] = e;
            rows[5] = f;
            rows[6] = g;
            rows[7] = h;
        }

        // Four columns of the same 16 rows.
        private static unsafe void LoadFour(byte* s, nint step, nint pair, byte* columns)
        {
            Vector128<byte> a = LoadQuarters(s, step, pair), b = LoadQuarters(s + 2 * step, step, pair);
            Vector128<byte> c = LoadQuarters(s + 4 * step, step, pair), d = LoadQuarters(s + 6 * step, step, pair);
            Weave(ref a, ref b, ref c, ref d);
            Weave(ref a, ref b, ref c, ref d);
            Weave(ref a, ref b, ref c, ref d);
            Weave(ref a, ref b, ref c, ref d);
            a.Store(columns);
            b.Store(columns + 16);
            c.Store(columns + 32);
            d.Store(columns + 48);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static unsafe Vector128<byte> LoadQuarters(byte* s, nint step, nint pair) =>
            Vector128.Create(*(uint*)s, *(uint*)(s + pair), *(uint*)(s + step), *(uint*)(s + step + pair)).AsByte();

        private static unsafe void StoreFour(byte* s, nint step, nint pair, byte* columns)
        {
            Vector128<byte> a = Vector128.Load(columns), b = Vector128.Load(columns + 16), c = Vector128.Load(columns + 32), d = Vector128.Load(columns + 48);
            Weave(ref a, ref b, ref c, ref d);
            Weave(ref a, ref b, ref c, ref d);
            StoreQuarters(a, s, step, pair);
            StoreQuarters(b, s + 2 * step, step, pair);
            StoreQuarters(c, s + 4 * step, step, pair);
            StoreQuarters(d, s + 6 * step, step, pair);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static unsafe void StoreQuarters(Vector128<byte> v, byte* s, nint step, nint pair)
        {
            *(uint*)s = v.AsUInt32().ToScalar();
            *(uint*)(s + pair) = v.AsUInt32().GetElement(1);
            *(uint*)(s + step) = v.AsUInt32().GetElement(2);
            *(uint*)(s + step + pair) = v.AsUInt32().GetElement(3);
        }

        // Filters a macroblock's outer edge, if it has one, and then the inner edges every four rows before end.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static unsafe void FilterEdges(byte* q, nint stride, in FilterInfo f, bool outer, int end, bool simple)
        {
            if (outer) FilterEdge(q, stride, f, true, simple);
            for (int k = 4; k < end; k += 4) FilterEdge(q + k * stride, stride, f, false, simple);
        }

        // Filters across the edge above row q, 16 samples along it. The simple filter moves two samples; the normal one two
        // where the variance is high, and otherwise six on a macroblock's edge and four on an inner one.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static unsafe void FilterEdge(byte* q, nint stride, in FilterInfo f, bool outer, bool simple)
        {
            Vector128<byte> sign = Vector128.Create((byte)0x80);
            Vector128<byte> p1 = Vector128.Load(q - 2 * stride), p0 = Vector128.Load(q - stride), q0 = Vector128.Load(q), q1 = Vector128.Load(q + stride);
            Vector128<byte> half = Vector128.ShiftRightLogical(Distance(p1, q1).AsUInt16(), 1).AsByte() & Vector128.Create((byte)0x7F), step = Distance(p0, q0);
            step = step + Vector128.Min(step, ~step);
            half = half + Vector128.Min(step, ~half);
            Vector128<byte> mask = AtMost(half, (byte)(outer ? f.limit + 4 : f.limit)), smooth = Vector128<byte>.Zero;
            Vector128<byte> p2 = default, q2 = default;
            if (!simple)
            {
                p2 = Vector128.Load(q - 3 * stride);
                q2 = Vector128.Load(q + 2 * stride);
                Vector128<byte> near = Vector128.Max(Distance(p1, p0), Distance(q1, q0));
                Vector128<byte> far = Vector128.Max(Distance(p2, p1), Distance(q2, q1));
                far = Vector128.Max(far, Vector128.Max(Distance(Vector128.Load(q - 4 * stride), p2), Distance(Vector128.Load(q + 3 * stride), q2)));
                mask &= AtMost(Vector128.Max(near, far), f.interior);
                smooth = AtMost(near, f.hevThreshold);
            }

            Vector128<sbyte> sp1 = (p1 ^ sign).AsSByte(), sp0 = (p0 ^ sign).AsSByte(), sq0 = (q0 ^ sign).AsSByte(), sq1 = (q1 ^ sign).AsSByte();
            Vector128<sbyte> delta = SubtractSaturate(sp1, sq1), rise = SubtractSaturate(sq0, sp0);
            if (!outer) delta = Vector128.AndNot(delta, smooth.AsSByte());
            delta = AddSaturate(AddSaturate(AddSaturate(delta, rise), rise), rise) & mask.AsSByte();

            // the two samples at the edge, by an eighth of the difference; five bits of it, sixteen too high
            Vector128<sbyte> narrow = outer ? Vector128.AndNot(delta, smooth.AsSByte()) : delta, sixteen = Vector128.Create((sbyte)16);
            Vector128<byte> down = Eighth(AddSaturate(narrow, Vector128.Create((sbyte)4))), up = Eighth(AddSaturate(narrow, Vector128.Create((sbyte)3)));
            sq0 = SubtractSaturate(sq0, down.AsSByte() - sixteen);
            sp0 = AddSaturate(sp0, up.AsSByte() - sixteen);
            if (outer && !simple)
            {
                Vector128<sbyte> wide = delta & smooth.AsSByte();
                Vector128<short> low = Vector128.WidenLower(wide) * Vector128.Create((short)9), high = Vector128.WidenUpper(wide) * Vector128.Create((short)9);
                Vector128<short> lowSum = low + Vector128.Create((short)63), highSum = high + Vector128.Create((short)63);
                Vector128<sbyte> a3 = Vector128.Narrow(Vector128.ShiftRightArithmetic(lowSum, 7), Vector128.ShiftRightArithmetic(highSum, 7));
                lowSum += low;
                highSum += high;
                Vector128<sbyte> a2 = Vector128.Narrow(Vector128.ShiftRightArithmetic(lowSum, 7), Vector128.ShiftRightArithmetic(highSum, 7));
                lowSum += low;
                highSum += high;
                Vector128<sbyte> a1 = Vector128.Narrow(Vector128.ShiftRightArithmetic(lowSum, 7), Vector128.ShiftRightArithmetic(highSum, 7));
                (AddSaturate((p2 ^ sign).AsSByte(), a3).AsByte() ^ sign).Store(q - 3 * stride);
                (SubtractSaturate((q2 ^ sign).AsSByte(), a3).AsByte() ^ sign).Store(q + 2 * stride);
                sp1 = AddSaturate(sp1, a2);
                sq1 = SubtractSaturate(sq1, a2);
                sp0 = AddSaturate(sp0, a1);
                sq0 = SubtractSaturate(sq0, a1);
            }
            else if (!simple)
            {
                Vector128<sbyte> outside = (Vector128.ShiftRightLogical((down + Vector128<byte>.One).AsUInt16(), 1).AsByte() & Vector128.Create((byte)0x7F)).AsSByte() - Vector128.Create((sbyte)8);
                outside &= smooth.AsSByte();
                sp1 = AddSaturate(sp1, outside);
                sq1 = SubtractSaturate(sq1, outside);
            }
            (sp0.AsByte() ^ sign).Store(q - stride);
            (sq0.AsByte() ^ sign).Store(q);
            if (simple) return;
            (sp1.AsByte() ^ sign).Store(q - 2 * stride);
            (sq1.AsByte() ^ sign).Store(q + stride);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<byte> Distance(Vector128<byte> a, Vector128<byte> b) => Vector128.Max(a, b) - Vector128.Min(a, b);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<byte> AtMost(Vector128<byte> v, byte limit) => Vector128.Equals(Vector128.Min(v, Vector128.Create(limit)), v);

        // Signed bytes over eight, rounded down, plus 16.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<byte> Eighth(Vector128<sbyte> v) =>
            Vector128.ShiftRightLogical((v.AsByte() ^ Vector128.Create((byte)0x80)).AsUInt16(), 3).AsByte() & Vector128.Create((byte)0x1F);
        #endregion

        #region upsampling
        // Writes the picture rows that a macroblock row completes, up to eight above its end, or all that are left. libwebp's
        // fancy upsampler: the rows 2k - 1 and 2k lie between the chroma rows k - 1 and k, weighted 9:3:3:1.
        private static unsafe void WriteRows(in Window w, int mby, bool last, int width, int height, ReadOnlySpan<byte> alpha, Span<byte> destination, int pitch, PixelLayout layout)
        {
            int half = (width + 1) >> 1, lastChroma = (height - 1) >> 1, size = ImageCodec.BytesPerPixel(layout);
            for (int k = mby == 0 ? 0 : 8 * mby - ChromaKept + 1, end = last ? height >> 1 : 8 * mby + ChromaKept; k <= end; k++)
            {
                nint above = (Math.Max(k - 1, 0) - 8 * mby + ChromaKept) * w.cs, below = (Math.Min(k, lastChroma) - 8 * mby + ChromaKept) * w.cs;
                Upsample(w.u + above, w.u + below, half, w.lines, w.lines + w.ys);
                Upsample(w.v + above, w.v + below, half, w.lines + 2 * w.ys, w.lines + 3 * w.ys);
                for (int y = Math.Max(2 * k - 1, 0); y <= 2 * k && y < height; y++)
                {
                    // an even row lies nearer to the chroma row below
                    byte* u = w.lines + ((y & 1) == 0 ? w.ys : 0) + 1;
                    ReadOnlySpan<byte> opacity = alpha.IsEmpty ? default : alpha.Slice(y * width, width);
                    Span<byte> row = destination.Slice(y * pitch, width * size);
                    fixed (byte* a = opacity, d = row)
                        WritePixels(w.y + (y - 16 * mby + LumaKept) * w.ys, u, u + 2 * w.ys, a, size == 4 ? d : w.pixels, width, layout == PixelLayout.BGRA8);
                    if (size != 4) PixelRows.FromRgba(new ReadOnlySpan<byte>(w.pixels, width * 4), row, width, layout);
                }
            }
        }

        // Doubles two chroma rows of count samples in both directions; sample x lands on 2x and 2x + 1 of the upper and lower
        // rows, which start one sample left of the picture.
        private static unsafe void Upsample(byte* top, byte* bottom, int count, byte* upper, byte* lower)
        {
            top[-1] = top[0];
            top[count] = top[count - 1];
            bottom[-1] = bottom[0];
            bottom[count] = bottom[count - 1];
            int x = 0;
            if (Vector256.IsHardwareAccelerated && Avx2.IsSupported)
                for (; x <= count; x += 32)
                {
                    Vector256<byte> a = Vector256.Load(top + x - 1), b = Vector256.Load(top + x), c = Vector256.Load(bottom + x - 1), d = Vector256.Load(bottom + x);
                    Vector256<byte> s = Avx2.Average(a, d), t = Avx2.Average(b, c), st = s ^ t, ad = a ^ d, bc = b ^ c;
                    Vector256<byte> mean = Avx2.Average(s, t) - ((ad | bc | st) & Vector256<byte>.One);
                    Vector256<byte> inner = Avx2.Average(mean, t) - (((bc & st) | (mean ^ t)) & Vector256<byte>.One);
                    Vector256<byte> outer = Avx2.Average(mean, s) - (((ad & st) | (mean ^ s)) & Vector256<byte>.One);
                    Vector256<byte> left = Avx2.Average(a, inner), right = Avx2.Average(b, outer);
                    StoreHalves(Avx2.UnpackLow(left, right), Avx2.UnpackHigh(left, right), upper + 2 * x);
                    left = Avx2.Average(c, outer);
                    right = Avx2.Average(d, inner);
                    StoreHalves(Avx2.UnpackLow(left, right), Avx2.UnpackHigh(left, right), lower + 2 * x);
                }
            for (; x <= count; x += 16)
            {
                Vector128<byte> a = Vector128.Load(top + x - 1), b = Vector128.Load(top + x), c = Vector128.Load(bottom + x - 1), d = Vector128.Load(bottom + x);
                Vector128<byte> s = Average(a, d), t = Average(b, c), st = s ^ t, ad = a ^ d, bc = b ^ c;
                Vector128<byte> mean = Average(s, t) - ((ad | bc | st) & Vector128<byte>.One);
                Vector128<byte> inner = Average(mean, t) - (((bc & st) | (mean ^ t)) & Vector128<byte>.One);
                Vector128<byte> outer = Average(mean, s) - (((ad & st) | (mean ^ s)) & Vector128<byte>.One);
                Vector128<byte> left = Average(a, inner), right = Average(b, outer);
                ZipLow(left, right).Store(upper + 2 * x);
                ZipHigh(left, right).Store(upper + 2 * x + 16);
                left = Average(c, outer);
                right = Average(d, inner);
                ZipLow(left, right).Store(lower + 2 * x);
                ZipHigh(left, right).Store(lower + 2 * x + 16);
            }
        }

        // One row of full-width y, u and v into RGBA8 or BGRA8, opaque when there is no alpha row. The samples may be read
        // past the width; alpha and the target are not touched there.
        private static unsafe void WritePixels(byte* y, byte* u, byte* v, byte* alpha, byte* target, int width, bool bgra)
        {
            byte* spare = stackalloc byte[80];
            int x = 0;
            if (Vector256.IsHardwareAccelerated && Avx2.IsSupported)
                for (; x + 32 <= width; x += 32)
                {
                    Vector256<byte> opacity = alpha == null ? Vector256<byte>.AllBitsSet : Vector256.Load(alpha + x);
                    WriteThirtyTwo(Vector256.Load(y + x), Vector256.Load(u + x), Vector256.Load(v + x), opacity, target + x * 4, bgra);
                }
            for (; x < width; x += 16)
            {
                byte* d = target + x * 4, a = alpha == null ? null : alpha + x;
                if (x + 16 > width)
                {
                    d = spare;
                    if (a != null) new ReadOnlySpan<byte>(a, width - x).CopyTo(new Span<byte>(a = spare + 64, 16));
                }
                WriteSixteen(Vector128.Load(y + x), Vector128.Load(u + x), Vector128.Load(v + x), a == null ? Vector128<byte>.AllBitsSet : Vector128.Load(a), d, bgra);
                if (d == spare) new ReadOnlySpan<byte>(spare, (width - x) * 4).CopyTo(new Span<byte>(target + x * 4, (width - x) * 4));
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static unsafe void WriteSixteen(Vector128<byte> y, Vector128<byte> u, Vector128<byte> v, Vector128<byte> alpha, byte* target, bool bgra)
        {
            Vector128<byte> zero = Vector128<byte>.Zero;
            ToRgb(ZipLow(zero, y).AsUInt16(), ZipLow(zero, u).AsUInt16(), ZipLow(zero, v).AsUInt16(), out Vector128<short> r0, out Vector128<short> g0, out Vector128<short> b0);
            ToRgb(ZipHigh(zero, y).AsUInt16(), ZipHigh(zero, u).AsUInt16(), ZipHigh(zero, v).AsUInt16(), out Vector128<short> r1, out Vector128<short> g1, out Vector128<short> b1);
            Vector128<byte> r = PackUnsigned(r0, r1), g = PackUnsigned(g0, g1), b = PackUnsigned(b0, b1);
            if (bgra) (r, b) = (b, r);
            Vector128<ushort> rgLow = ZipLow(r, g).AsUInt16(), rgHigh = ZipHigh(r, g).AsUInt16(), baLow = ZipLow(b, alpha).AsUInt16(), baHigh = ZipHigh(b, alpha).AsUInt16();
            ZipLow(rgLow, baLow).AsByte().Store(target);
            ZipHigh(rgLow, baLow).AsByte().Store(target + 16);
            ZipLow(rgHigh, baHigh).AsByte().Store(target + 32);
            ZipHigh(rgHigh, baHigh).AsByte().Store(target + 48);
        }

        // BT.601 limited-range YUV to RGB in libwebp's 14-bit fixed point; the samples sit in the high bytes.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void ToRgb(Vector128<ushort> y, Vector128<ushort> u, Vector128<ushort> v, out Vector128<short> r, out Vector128<short> g, out Vector128<short> b)
        {
            Vector128<ushort> luma = MultiplyHigh(y, 19077), blue = Vector128.Create((ushort)17685);
            r = Vector128.ShiftRightArithmetic((luma + MultiplyHigh(v, 26149)).AsInt16() - Vector128.Create((short)14234), 6);
            g = Vector128.ShiftRightArithmetic((luma - MultiplyHigh(u, 6419) - MultiplyHigh(v, 13320)).AsInt16() + Vector128.Create((short)8708), 6);
            b = Vector128.ShiftRightLogical(Vector128.Max(luma + MultiplyHigh(u, 33050), blue) - blue, 6).AsInt16();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static unsafe void WriteThirtyTwo(Vector256<byte> y, Vector256<byte> u, Vector256<byte> v, Vector256<byte> alpha, byte* target, bool bgra)
        {
            // quarters in the order 0, 2, 1, 3, so that interleaving within each half keeps the pixels in order
            Vector256<byte> zero = Vector256<byte>.Zero;
            y = Avx2.Permute4x64(y.AsUInt64(), 0xD8).AsByte();
            u = Avx2.Permute4x64(u.AsUInt64(), 0xD8).AsByte();
            v = Avx2.Permute4x64(v.AsUInt64(), 0xD8).AsByte();
            alpha = Avx2.Permute4x64(alpha.AsUInt64(), 0xD8).AsByte();
            ToRgb(Avx2.UnpackLow(zero, y).AsUInt16(), Avx2.UnpackLow(zero, u).AsUInt16(), Avx2.UnpackLow(zero, v).AsUInt16(), out Vector256<short> r0, out Vector256<short> g0, out Vector256<short> b0);
            ToRgb(Avx2.UnpackHigh(zero, y).AsUInt16(), Avx2.UnpackHigh(zero, u).AsUInt16(), Avx2.UnpackHigh(zero, v).AsUInt16(), out Vector256<short> r1, out Vector256<short> g1, out Vector256<short> b1);
            Vector256<byte> r = Avx2.PackUnsignedSaturate(r0, r1), g = Avx2.PackUnsignedSaturate(g0, g1), b = Avx2.PackUnsignedSaturate(b0, b1);
            if (bgra) (r, b) = (b, r);
            Vector256<ushort> rg = Avx2.UnpackLow(r, g).AsUInt16(), ba = Avx2.UnpackLow(b, alpha).AsUInt16();
            StoreHalves(Avx2.UnpackLow(rg, ba).AsByte(), Avx2.UnpackHigh(rg, ba).AsByte(), target);
            rg = Avx2.UnpackHigh(r, g).AsUInt16();
            ba = Avx2.UnpackHigh(b, alpha).AsUInt16();
            StoreHalves(Avx2.UnpackLow(rg, ba).AsByte(), Avx2.UnpackHigh(rg, ba).AsByte(), target + 64);
        }

        // Stores two vectors interleaved by half.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static unsafe void StoreHalves(Vector256<byte> a, Vector256<byte> b, byte* target)
        {
            Avx2.Permute2x128(a, b, 0x20).Store(target);
            Avx2.Permute2x128(a, b, 0x31).Store(target + 32);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void ToRgb(Vector256<ushort> y, Vector256<ushort> u, Vector256<ushort> v, out Vector256<short> r, out Vector256<short> g, out Vector256<short> b)
        {
            Vector256<ushort> luma = MultiplyHigh(y, 19077), blue = Vector256.Create((ushort)17685);
            r = Vector256.ShiftRightArithmetic((luma + MultiplyHigh(v, 26149)).AsInt16() - Vector256.Create((short)14234), 6);
            g = Vector256.ShiftRightArithmetic((luma - MultiplyHigh(u, 6419) - MultiplyHigh(v, 13320)).AsInt16() + Vector256.Create((short)8708), 6);
            b = Vector256.ShiftRightLogical(Avx2.SubtractSaturate(luma + MultiplyHigh(u, 33050), blue), 6).AsInt16();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector256<ushort> MultiplyHigh(Vector256<ushort> a, ushort k) => Avx2.MultiplyHigh(a, Vector256.Create(k));
        #endregion
    }
}
