using System.Buffers.Binary;

namespace RealtimeTranscription.Core;

public enum PcmEncoding { Integer, Float }

/// <summary>Immutable description of one interleaved WASAPI sample frame.</summary>
public sealed record PcmInputFormat(int SampleRate,int Channels,int BitsPerSample,int BlockAlign,PcmEncoding Encoding)
{
    public void Validate()
    {
        if(SampleRate is <8000 or >384000||Channels is <1 or >64)
            throw new NotSupportedException("麦克风采样率或声道数不受支持。");
        bool supported=Encoding switch{PcmEncoding.Integer=>BitsPerSample is 8 or 16 or 24 or 32,PcmEncoding.Float=>BitsPerSample is 32 or 64,_=>false};
        if(!supported||BlockAlign!=Channels*(BitsPerSample/8))
            throw new NotSupportedException("麦克风采样编码或样本对齐格式不受支持。");
    }
    public override string ToString()=>$"{SampleRate} Hz / {Channels} ch / {BitsPerSample} bit {Encoding} / align {BlockAlign}";
}

public sealed class PcmDecoder
{
    public PcmInputFormat Format { get; }
    public PcmDecoder(PcmInputFormat format){format.Validate();Format=format;}
    public void FillSilence(Span<byte> bytes)
    {
        if(bytes.Length%Format.BlockAlign!=0)throw new ArgumentException("音频块没有按样本对齐。");
        // PCM8 is unsigned: its zero amplitude is 0x80. All supported signed
        // integer and IEEE float formats encode silence with zero bytes.
        bytes.Fill(Format.Encoding==PcmEncoding.Integer&&Format.BitsPerSample==8?(byte)0x80:(byte)0);
    }
    public float[] Decode(ReadOnlySpan<byte> bytes,out float rms)
    {
        int blockAlign=Format.BlockAlign;
        if(bytes.Length%blockAlign!=0)throw new ArgumentException("音频块没有按样本对齐。");
        int frames=bytes.Length/blockAlign;
        var mono=new float[frames];
        if(frames==0){rms=0;return mono;}
        double energy=0;
        int channels=Format.Channels;
        // Fast paths for common WASAPI shared-mode formats (IEEE Float32 and PCM16).
        if(Format.Encoding==PcmEncoding.Float&&Format.BitsPerSample==32)
        {
            if(channels==1)
            {
                for(int i=0;i<frames;i++)
                {
                    double s=BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(i*4,4)));
                    float v=(float)(double.IsFinite(s)?Math.Clamp(s,-1,1):0);
                    mono[i]=v;energy+=v*v;
                }
            }
            else if(channels==2)
            {
                for(int i=0;i<frames;i++)
                {
                    int o=i*8;
                    double l=BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(o,4)));
                    double r=BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(o+4,4)));
                    double sum=(double.IsFinite(l)?Math.Clamp(l,-1,1):0)+(double.IsFinite(r)?Math.Clamp(r,-1,1):0);
                    float v=(float)(sum*0.5);
                    mono[i]=v;energy+=v*v;
                }
            }
            else
            {
                double inv=1.0/channels;
                for(int i=0;i<frames;i++)
                {
                    int row=i*blockAlign;double sum=0;
                    for(int ch=0;ch<channels;ch++)
                    {
                        double s=BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(row+ch*4,4)));
                        sum+=double.IsFinite(s)?Math.Clamp(s,-1,1):0;
                    }
                    float v=(float)(sum*inv);
                    mono[i]=v;energy+=v*v;
                }
            }
        }
        else if(Format.Encoding==PcmEncoding.Integer&&Format.BitsPerSample==16)
        {
            double inv=1.0/(32768.0*channels);
            for(int i=0;i<frames;i++)
            {
                int row=i*blockAlign;int sum=0;
                for(int ch=0;ch<channels;ch++)sum+=BinaryPrimitives.ReadInt16LittleEndian(bytes.Slice(row+ch*2,2));
                float v=(float)(sum*inv);
                mono[i]=v;energy+=v*v;
            }
        }
        else
        {
            int stride=Format.BitsPerSample/8;
            for(int i=0;i<frames;i++)
            {
                double sum=0;
                for(int ch=0;ch<channels;ch++)
                {
                    var data=bytes.Slice(i*blockAlign+ch*stride,stride);
                    double sample=Format.Encoding==PcmEncoding.Float
                        ? Format.BitsPerSample==32 ? BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(data)) : BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64LittleEndian(data))
                        : Format.BitsPerSample switch
                        {
                            8=>(data[0]-128)/128.0,
                            16=>BinaryPrimitives.ReadInt16LittleEndian(data)/32768.0,
                            24=>(((data[0]|data[1]<<8|data[2]<<16)<<8)>>8)/8388608.0,
                            32=>BinaryPrimitives.ReadInt32LittleEndian(data)/2147483648.0,
                            _=>throw new NotSupportedException()
                        };
                    sum+=double.IsFinite(sample)?Math.Clamp(sample,-1,1):0;
                }
                mono[i]=(float)(sum/channels);energy+=mono[i]*mono[i];
            }
        }
        rms=(float)Math.Sqrt(energy/frames);
        return mono;
    }
}
