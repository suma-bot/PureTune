using System.Collections.Concurrent;
namespace CloudLitePlayer.Services { public static class DiagnosticLogger { public static void Info(string a,string b){} public static void Warn(string a,string b){} public static void Error(string a,string b,Exception? e=null){} } }
namespace ManagedBass
{
    [Flags] public enum BassFlags { Decode=1,Float=2,Prescan=4,MixerNonStop=8,MixerChanNoRampin=16,AutoFree=32,MixerChanPause=64 }
    public enum Configuration { NetBufferLength,NetPreBuffer,NetReadTimeOut,NetTimeOut,UpdatePeriod,PlaybackBufferLength }
    public enum DeviceInitFlags { Default } public enum Errors { OK,Already,Unknown } public enum ChannelAttribute { Volume } public enum PositionFlags { Bytes }
    [Flags] public enum SyncFlags { End=1,Mixtime=2 }
    public delegate void SyncProcedure(int sync,int channel,int data,IntPtr user);
    public static class Bass
    {
        public static readonly ConcurrentDictionary<int,string> Live = new();
        public static readonly ConcurrentDictionary<int,SyncProcedure> Syncs = new();
        public static readonly ConcurrentDictionary<string,(ManualResetEventSlim Started,ManualResetEventSlim Release)> Gates = new();
        public static string? LastUrl;
        static int _handle;
        public static int New(string url) { LastUrl=url; if(Gates.TryGetValue(url,out var gate)){gate.Started.Set();gate.Release.Wait();} if(url=="fail" || url.StartsWith("https://fail.example"))return 0; int h=Interlocked.Increment(ref _handle); Live[h]=url;return h; }
        public static void Configure(Configuration c,int v){} public static string NetAgent {get;set;}="";
        public static bool Init(int d,int f,DeviceInitFlags flags)=>true; public static Errors LastError=>Errors.Unknown; public static string Version=>"fake";
        public static int PluginLoad(string p)=>1; public static bool PluginFree(int h)=>true;
        public static bool ChannelPlay(int h,bool r)=>true; public static bool ChannelSetAttribute(int h,ChannelAttribute a,float v)=>true;
        public static int CreateStream(string p,long offset,long length,BassFlags f)=>New(p);
        public static int CreateStream(string p,int offset,BassFlags f,object? cb,IntPtr u)=>New(p);
        public static long ChannelGetLength(int h,PositionFlags f)=>48000;
        public static double ChannelBytes2Seconds(int h,long b)=>b/48000.0;
        public static long ChannelSeconds2Bytes(int h,double s)=>(long)(s*48000);
        public static bool ChannelSetPosition(int h,long p,PositionFlags f)=>true;
        public static bool StreamFree(int h){Live.TryRemove(h,out _);Syncs.TryRemove(h,out _);return true;}
        public static bool Free()=>true;
        public static void End(int h){if(Syncs.TryGetValue(h,out var sync))sync(0,h,0,IntPtr.Zero);}
    }
}
namespace ManagedBass.Mix
{
    using ManagedBass;
    public static class BassMix
    {
        public static int CreateMixerStream(int r,int c,BassFlags f)=>Bass.New("mixer");
        public static bool MixerAddChannel(int m,int c,BassFlags f)=>true;
        public static bool MixerRemoveChannel(int h)=>true;
        public static int ChannelSetSync(int h,SyncFlags f,long p,SyncProcedure cb,IntPtr u){Bass.Syncs[h]=cb;return 1;}
        public static long ChannelGetPosition(int h,PositionFlags f)=>0;
        public static bool ChannelSetPosition(int h,long p,PositionFlags f)=>true;
        public static BassFlags ChannelFlags(int h,BassFlags f,BassFlags m)=>f;
    }
}
