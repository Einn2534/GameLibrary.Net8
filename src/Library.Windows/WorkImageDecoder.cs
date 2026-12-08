using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Library.Core;

namespace Library.Windows;

public static class WorkImageDecoder
{
    public static byte[] Normalize(byte[] bytes)
    {
        if(bytes.Length>5*1024*1024)throw new InvalidDataException("画像は5MiB以内で指定してください。");
        using var stream=new MemoryStream(bytes,false);
        var decoder=BitmapDecoder.Create(stream,BitmapCreateOptions.IgnoreColorProfile,BitmapCacheOption.OnLoad);
        if(decoder.Frames.Count!=1)throw new InvalidDataException("画像の構成や解像度を確認できません。");
        var frame=decoder.Frames[0];
        if(frame.PixelWidth<=0||frame.PixelHeight<=0||(long)frame.PixelWidth*frame.PixelHeight>40000000)throw new InvalidDataException("画像の構成や解像度を確認できません。");
        var encoder=new PngBitmapEncoder();encoder.Frames.Add(BitmapFrame.Create(frame));
        using var output=new MemoryStream();encoder.Save(output);
        if(output.Length>5*1024*1024)throw new InvalidDataException("画像は5MiB以内で指定してください。");
        var normalized=output.ToArray();Decode(normalized);return normalized;
    }
    public static WorkImageInfo Decode(byte[] bytes)
    {
        try
        {
        using var stream=new MemoryStream(bytes,false);
        var decoder=BitmapDecoder.Create(stream,BitmapCreateOptions.IgnoreColorProfile,BitmapCacheOption.OnLoad);
        if(decoder.Frames.Count!=1||decoder is not(PngBitmapDecoder or JpegBitmapDecoder))throw new InvalidDataException("PNGまたはJPEG画像を指定してください。");
        var frame=decoder.Frames[0];int width=frame.PixelWidth,height=frame.PixelHeight;
        if(width<=0||height<=0||(long)width*height>40000000)throw new InvalidDataException("画像の構成や解像度を確認できません。");
        var pixels=new FormatConvertedBitmap(frame,PixelFormats.Bgra32,null,0);
        pixels.CopyPixels(new byte[checked(width*height*4)],checked(width*4),0);
        return new(decoder is PngBitmapDecoder?"png":"mjpeg",width,height);
        }
        catch(Exception e)when(e is FormatException or NotSupportedException or ArgumentException or System.Runtime.InteropServices.COMException)
        {throw new InvalidDataException("画像の構成や解像度を確認できません。",e);}
    }
}
