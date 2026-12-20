using System.Runtime.InteropServices;

namespace SIQuester.Helpers.MediaFoundation;

// Minimal Media Foundation declarations (mfapi.h, mfobjects.h, mfreadwrite.h).
// Only built-in Windows codecs are used: nothing is installed with the program.

[ComImport, Guid("2cd2d921-c447-44a7-a13c-4adabfc247e3"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMFAttributes
{
    void GetItem([In] ref Guid guidKey, IntPtr pValue);
    void GetItemType([In] ref Guid guidKey, out int pType);
    void CompareItem([In] ref Guid guidKey, IntPtr value, [MarshalAs(UnmanagedType.Bool)] out bool pbResult);
    void Compare(IMFAttributes pTheirs, int matchType, [MarshalAs(UnmanagedType.Bool)] out bool pbResult);
    void GetUINT32([In] ref Guid guidKey, out int punValue);
    void GetUINT64([In] ref Guid guidKey, out long punValue);
    void GetDouble([In] ref Guid guidKey, out double pfValue);
    void GetGUID([In] ref Guid guidKey, out Guid pguidValue);
    void GetStringLength([In] ref Guid guidKey, out int pcchLength);
    void GetString([In] ref Guid guidKey, IntPtr pwszValue, int cchBufSize, IntPtr pcchLength);
    void GetAllocatedString([In] ref Guid guidKey, out IntPtr ppwszValue, out int pcchLength);
    void GetBlobSize([In] ref Guid guidKey, out int pcbBlobSize);
    void GetBlob([In] ref Guid guidKey, IntPtr pBuf, int cbBufSize, IntPtr pcbBlobSize);
    void GetAllocatedBlob([In] ref Guid guidKey, out IntPtr ip, out int pcbSize);
    void GetUnknown([In] ref Guid guidKey, [In] ref Guid riid, out IntPtr ppv);
    void SetItem([In] ref Guid guidKey, IntPtr value);
    void DeleteItem([In] ref Guid guidKey);
    void DeleteAllItems();
    void SetUINT32([In] ref Guid guidKey, int unValue);
    void SetUINT64([In] ref Guid guidKey, long unValue);
    void SetDouble([In] ref Guid guidKey, double fValue);
    void SetGUID([In] ref Guid guidKey, [In] ref Guid guidValue);
    void SetString([In] ref Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string wszValue);
    void SetBlob([In] ref Guid guidKey, IntPtr pBuf, int cbBufSize);
    void SetUnknown([In] ref Guid guidKey, [MarshalAs(UnmanagedType.IUnknown)] object pUnknown);
    void LockStore();
    void UnlockStore();
    void GetCount(out int pcItems);
    void GetItemByIndex(int unIndex, out Guid pguidKey, IntPtr pValue);
    void CopyAllItems(IMFAttributes pDest);
}

[ComImport, Guid("44ae0fa8-ea31-4109-8d2e-4cae4997c555"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMFMediaType : IMFAttributes
{
    new void GetItem([In] ref Guid guidKey, IntPtr pValue);
    new void GetItemType([In] ref Guid guidKey, out int pType);
    new void CompareItem([In] ref Guid guidKey, IntPtr value, [MarshalAs(UnmanagedType.Bool)] out bool pbResult);
    new void Compare(IMFAttributes pTheirs, int matchType, [MarshalAs(UnmanagedType.Bool)] out bool pbResult);
    new void GetUINT32([In] ref Guid guidKey, out int punValue);
    new void GetUINT64([In] ref Guid guidKey, out long punValue);
    new void GetDouble([In] ref Guid guidKey, out double pfValue);
    new void GetGUID([In] ref Guid guidKey, out Guid pguidValue);
    new void GetStringLength([In] ref Guid guidKey, out int pcchLength);
    new void GetString([In] ref Guid guidKey, IntPtr pwszValue, int cchBufSize, IntPtr pcchLength);
    new void GetAllocatedString([In] ref Guid guidKey, out IntPtr ppwszValue, out int pcchLength);
    new void GetBlobSize([In] ref Guid guidKey, out int pcbBlobSize);
    new void GetBlob([In] ref Guid guidKey, IntPtr pBuf, int cbBufSize, IntPtr pcbBlobSize);
    new void GetAllocatedBlob([In] ref Guid guidKey, out IntPtr ip, out int pcbSize);
    new void GetUnknown([In] ref Guid guidKey, [In] ref Guid riid, out IntPtr ppv);
    new void SetItem([In] ref Guid guidKey, IntPtr value);
    new void DeleteItem([In] ref Guid guidKey);
    new void DeleteAllItems();
    new void SetUINT32([In] ref Guid guidKey, int unValue);
    new void SetUINT64([In] ref Guid guidKey, long unValue);
    new void SetDouble([In] ref Guid guidKey, double fValue);
    new void SetGUID([In] ref Guid guidKey, [In] ref Guid guidValue);
    new void SetString([In] ref Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string wszValue);
    new void SetBlob([In] ref Guid guidKey, IntPtr pBuf, int cbBufSize);
    new void SetUnknown([In] ref Guid guidKey, [MarshalAs(UnmanagedType.IUnknown)] object pUnknown);
    new void LockStore();
    new void UnlockStore();
    new void GetCount(out int pcItems);
    new void GetItemByIndex(int unIndex, out Guid pguidKey, IntPtr pValue);
    new void CopyAllItems(IMFAttributes pDest);

    void GetMajorType(out Guid pguidMajorType);
    void IsCompressedFormat([MarshalAs(UnmanagedType.Bool)] out bool pfCompressed);
    [PreserveSig] int IsEqual(IMFMediaType pIMediaType, out int pdwFlags);
    void GetRepresentation(Guid guidRepresentation, out IntPtr ppvRepresentation);
    void FreeRepresentation(Guid guidRepresentation, IntPtr pvRepresentation);
}

[ComImport, Guid("045fa593-8799-42b8-bc8d-8968c6453507"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMFMediaBuffer
{
    void Lock(out IntPtr ppbBuffer, out int pcbMaxLength, out int pcbCurrentLength);
    void Unlock();
    void GetCurrentLength(out int pcbCurrentLength);
    void SetCurrentLength(int cbCurrentLength);
    void GetMaxLength(out int pcbMaxLength);
}

[ComImport, Guid("c40a00f2-b93a-4d80-ae8c-5a1c634f58e4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMFSample : IMFAttributes
{
    new void GetItem([In] ref Guid guidKey, IntPtr pValue);
    new void GetItemType([In] ref Guid guidKey, out int pType);
    new void CompareItem([In] ref Guid guidKey, IntPtr value, [MarshalAs(UnmanagedType.Bool)] out bool pbResult);
    new void Compare(IMFAttributes pTheirs, int matchType, [MarshalAs(UnmanagedType.Bool)] out bool pbResult);
    new void GetUINT32([In] ref Guid guidKey, out int punValue);
    new void GetUINT64([In] ref Guid guidKey, out long punValue);
    new void GetDouble([In] ref Guid guidKey, out double pfValue);
    new void GetGUID([In] ref Guid guidKey, out Guid pguidValue);
    new void GetStringLength([In] ref Guid guidKey, out int pcchLength);
    new void GetString([In] ref Guid guidKey, IntPtr pwszValue, int cchBufSize, IntPtr pcchLength);
    new void GetAllocatedString([In] ref Guid guidKey, out IntPtr ppwszValue, out int pcchLength);
    new void GetBlobSize([In] ref Guid guidKey, out int pcbBlobSize);
    new void GetBlob([In] ref Guid guidKey, IntPtr pBuf, int cbBufSize, IntPtr pcbBlobSize);
    new void GetAllocatedBlob([In] ref Guid guidKey, out IntPtr ip, out int pcbSize);
    new void GetUnknown([In] ref Guid guidKey, [In] ref Guid riid, out IntPtr ppv);
    new void SetItem([In] ref Guid guidKey, IntPtr value);
    new void DeleteItem([In] ref Guid guidKey);
    new void DeleteAllItems();
    new void SetUINT32([In] ref Guid guidKey, int unValue);
    new void SetUINT64([In] ref Guid guidKey, long unValue);
    new void SetDouble([In] ref Guid guidKey, double fValue);
    new void SetGUID([In] ref Guid guidKey, [In] ref Guid guidValue);
    new void SetString([In] ref Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string wszValue);
    new void SetBlob([In] ref Guid guidKey, IntPtr pBuf, int cbBufSize);
    new void SetUnknown([In] ref Guid guidKey, [MarshalAs(UnmanagedType.IUnknown)] object pUnknown);
    new void LockStore();
    new void UnlockStore();
    new void GetCount(out int pcItems);
    new void GetItemByIndex(int unIndex, out Guid pguidKey, IntPtr pValue);
    new void CopyAllItems(IMFAttributes pDest);

    void GetSampleFlags(out int pdwSampleFlags);
    void SetSampleFlags(int dwSampleFlags);
    void GetSampleTime(out long phnsSampleTime);
    void SetSampleTime(long hnsSampleTime);
    void GetSampleDuration(out long phnsSampleDuration);
    void SetSampleDuration(long hnsSampleDuration);
    void GetBufferCount(out int pdwBufferCount);
    void GetBufferByIndex(int dwIndex, out IMFMediaBuffer ppBuffer);
    void ConvertToContiguousBuffer(out IMFMediaBuffer ppBuffer);
    void AddBuffer(IMFMediaBuffer pBuffer);
    void RemoveBufferByIndex(int dwIndex);
    void RemoveAllBuffers();
    void GetTotalLength(out int pcbTotalLength);
    void CopyToBuffer(IMFMediaBuffer pBuffer);
}

[ComImport, Guid("70ae66f2-c809-4e4f-8915-bdcb406b7993"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMFSourceReader
{
    void GetStreamSelection(int dwStreamIndex, [MarshalAs(UnmanagedType.Bool)] out bool pfSelected);
    void SetStreamSelection(int dwStreamIndex, [MarshalAs(UnmanagedType.Bool)] bool fSelected);
    [PreserveSig] int GetNativeMediaType(int dwStreamIndex, int dwMediaTypeIndex, out IMFMediaType ppMediaType);
    void GetCurrentMediaType(int dwStreamIndex, out IMFMediaType ppMediaType);
    [PreserveSig] int SetCurrentMediaType(int dwStreamIndex, IntPtr pdwReserved, IMFMediaType pMediaType);
    void SetCurrentPosition([In] ref Guid guidTimeFormat, IntPtr varPosition);
    void ReadSample(int dwStreamIndex, int dwControlFlags, out int pdwActualStreamIndex, out int pdwStreamFlags, out long pllTimestamp, out IMFSample? ppSample);
    void Flush(int dwStreamIndex);
    void GetServiceForStream(int dwStreamIndex, [In] ref Guid guidService, [In] ref Guid riid, out IntPtr ppvObject);
    [PreserveSig] int GetPresentationAttribute(int dwStreamIndex, [In] ref Guid guidAttribute, out PropVariant pvarAttribute);
}

[ComImport, Guid("3137f1cd-fe5e-4805-a5d8-fb477448cb3d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMFSinkWriter
{
    void AddStream(IMFMediaType pTargetMediaType, out int pdwStreamIndex);
    void SetInputMediaType(int dwStreamIndex, IMFMediaType pInputMediaType, IMFAttributes? pEncodingParameters);
    void BeginWriting();
    void WriteSample(int dwStreamIndex, IMFSample pSample);
    void SendStreamTick(int dwStreamIndex, long llTimestamp);
    void PlaceMarker(int dwStreamIndex, IntPtr pvContext);
    void NotifyEndOfSegment(int dwStreamIndex);
    void Flush(int dwStreamIndex);
    void Finalize_();
    void GetServiceForStream(int dwStreamIndex, [In] ref Guid guidService, [In] ref Guid riid, out IntPtr ppvObject);
    void GetStatistics(int dwStreamIndex, IntPtr pStats);
}

/// <summary>
/// PROPVARIANT holding a number (all we read is MF_PD_DURATION, VT_UI8).
/// </summary>
[StructLayout(LayoutKind.Explicit, Size = 24)]
internal struct PropVariant
{
    [FieldOffset(0)] public ushort VarType;
    [FieldOffset(8)] public long Value;
}

internal static class MF
{
    private const int MF_VERSION = 0x0002_0070;

    public const int SourceReaderAllStreams = unchecked((int)0xFFFFFFFE);
    public const int SourceReaderAnyStream = unchecked((int)0xFFFFFFFE);
    public const int SourceReaderFirstAudioStream = unchecked((int)0xFFFFFFFD);
    public const int SourceReaderFirstVideoStream = unchecked((int)0xFFFFFFFC);
    public const int SourceReaderMediaSource = unchecked((int)0xFFFFFFFF);

    public const int ReaderFlagError = 0x1;
    public const int ReaderFlagEndOfStream = 0x2;
    public const int ReaderFlagStreamTick = 0x100;

    public const int E_InvalidStreamNumber = unchecked((int)0xC00D36B3);
    public const int E_NoMoreTypes = unchecked((int)0xC00D36B9);

    public const int VideoInterlaceProgressive = 2;
    public const int H264ProfileMain = 77;

    // Attribute keys
    public static readonly Guid MT_MAJOR_TYPE = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
    public static readonly Guid MT_SUBTYPE = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
    public static readonly Guid MT_ALL_SAMPLES_INDEPENDENT = new("c9173739-5e56-461c-b713-46fb995cb95f");
    public static readonly Guid MT_AUDIO_NUM_CHANNELS = new("37e48bf5-645e-4c5b-89de-ada9e29b696a");
    public static readonly Guid MT_AUDIO_SAMPLES_PER_SECOND = new("5faeeae7-0290-4c31-9e8a-c534f68d9dba");
    public static readonly Guid MT_AUDIO_AVG_BYTES_PER_SECOND = new("1aab75c8-cfef-451c-ab95-ac034b8e1731");
    public static readonly Guid MT_AUDIO_BLOCK_ALIGNMENT = new("322de230-9eeb-43bd-ab7a-ff412251541d");
    public static readonly Guid MT_AUDIO_BITS_PER_SAMPLE = new("f2deb57f-40fa-4764-aa33-ed4f2d1ff669");
    public static readonly Guid MT_FRAME_SIZE = new("1652c33d-d6b2-4012-b834-72030849a37d");
    public static readonly Guid MT_FRAME_RATE = new("c459a2e8-3d2c-4e44-b132-fee5156c7bb0");
    public static readonly Guid MT_PIXEL_ASPECT_RATIO = new("c6376a1e-8d0a-4027-be45-6d9a0ad39bb6");
    public static readonly Guid MT_INTERLACE_MODE = new("e2724bb8-e676-4806-b4b2-a8d6efb44ccd");
    public static readonly Guid MT_AVG_BITRATE = new("20332624-fb0d-4d9e-bd0d-cbf6786c102e");
    public static readonly Guid MT_MPEG2_PROFILE = new("ad76a80b-2d5c-4e0b-b375-64e520137036");
    public static readonly Guid PD_DURATION = new("6c990d33-bb8e-477a-8598-0d5d96fcd88a");
    public static readonly Guid TRANSCODE_CONTAINERTYPE = new("150ff23f-4abc-478b-ac4f-e1916fba1cca");
    public static readonly Guid READWRITE_ENABLE_HARDWARE_TRANSFORMS = new("a634a91c-822b-41b9-a494-4de4643612b0");
    public static readonly Guid SOURCE_READER_ENABLE_ADVANCED_VIDEO_PROCESSING = new("0f81da2c-b537-4672-a8b2-a681b17307a3");

    // Values
    public static readonly Guid MediaType_Audio = new("73647561-0000-0010-8000-00AA00389B71");
    public static readonly Guid MediaType_Video = new("73646976-0000-0010-8000-00AA00389B71");
    public static readonly Guid AudioFormat_PCM = new("00000001-0000-0010-8000-00AA00389B71");
    public static readonly Guid AudioFormat_Float = new("00000003-0000-0010-8000-00AA00389B71");
    public static readonly Guid AudioFormat_MP3 = new("00000055-0000-0010-8000-00AA00389B71");
    public static readonly Guid AudioFormat_AAC = new("00001610-0000-0010-8000-00AA00389B71");
    public static readonly Guid VideoFormat_NV12 = new("3231564E-0000-0010-8000-00AA00389B71");
    public static readonly Guid VideoFormat_H264 = new("34363248-0000-0010-8000-00AA00389B71");
    public static readonly Guid ContainerType_MP3 = new("e438b912-83f1-4de6-9e3a-9ffbc6dd24d1");
    public static readonly Guid ContainerType_MPEG4 = new("dc6cd05d-b9d0-40ef-bd35-fa622c1ab28a");

    [DllImport("mfplat.dll", ExactSpelling = true, PreserveSig = false)]
    public static extern void MFStartup(int version, int dwFlags = 0);

    [DllImport("mfplat.dll", ExactSpelling = true, PreserveSig = false)]
    public static extern void MFShutdown();

    [DllImport("mfplat.dll", ExactSpelling = true, PreserveSig = false)]
    public static extern void MFCreateMediaType(out IMFMediaType ppMFType);

    [DllImport("mfplat.dll", ExactSpelling = true, PreserveSig = false)]
    public static extern void MFCreateAttributes(out IMFAttributes ppMFAttributes, int cInitialSize);

    [DllImport("mfplat.dll", ExactSpelling = true, PreserveSig = false)]
    public static extern void MFCreateSample(out IMFSample ppIMFSample);

    [DllImport("mfplat.dll", ExactSpelling = true, PreserveSig = false)]
    public static extern void MFCreateMemoryBuffer(int cbMaxLength, out IMFMediaBuffer ppBuffer);

    [DllImport("mfreadwrite.dll", ExactSpelling = true, PreserveSig = false)]
    public static extern void MFCreateSourceReaderFromURL(
        [MarshalAs(UnmanagedType.LPWStr)] string pwszURL,
        IMFAttributes? pAttributes,
        out IMFSourceReader ppSourceReader);

    [DllImport("mfreadwrite.dll", ExactSpelling = true, PreserveSig = false)]
    public static extern void MFCreateSinkWriterFromURL(
        [MarshalAs(UnmanagedType.LPWStr)] string pwszOutputURL,
        IntPtr pByteStream,
        IMFAttributes? pAttributes,
        out IMFSinkWriter ppSinkWriter);

    /// <summary>
    /// Starts Media Foundation for the duration of the returned object.
    /// </summary>
    public static IDisposable Start()
    {
        MFStartup(MF_VERSION);
        return new Shutdown();
    }

    public static void Release(object? comObject)
    {
        if (comObject != null && Marshal.IsComObject(comObject))
        {
            Marshal.ReleaseComObject(comObject);
        }
    }

    public static void Set(this IMFAttributes attributes, Guid key, int value) => attributes.SetUINT32(ref key, value);

    public static void Set(this IMFAttributes attributes, Guid key, long value) => attributes.SetUINT64(ref key, value);

    public static void Set(this IMFAttributes attributes, Guid key, Guid value) => attributes.SetGUID(ref key, ref value);

    public static void Set(this IMFAttributes attributes, Guid key, int high, int low) =>
        attributes.SetUINT64(ref key, ((long)high << 32) | (uint)low);

    public static int GetInt(this IMFAttributes attributes, Guid key, int defaultValue)
    {
        try
        {
            attributes.GetUINT32(ref key, out var value);
            return value;
        }
        catch (COMException)
        {
            return defaultValue;
        }
    }

    public static (int High, int Low) GetPair(this IMFAttributes attributes, Guid key, int defaultHigh, int defaultLow)
    {
        try
        {
            attributes.GetUINT64(ref key, out var value);
            return ((int)(value >> 32), (int)(value & 0xFFFFFFFF));
        }
        catch (COMException)
        {
            return (defaultHigh, defaultLow);
        }
    }

    public static Guid GetGuid(this IMFAttributes attributes, Guid key)
    {
        attributes.GetGUID(ref key, out var value);
        return value;
    }

    /// <summary>
    /// Media duration in 100-ns units, or 0 when unknown.
    /// </summary>
    public static long GetDuration(IMFSourceReader reader)
    {
        var key = PD_DURATION;
        return reader.GetPresentationAttribute(SourceReaderMediaSource, ref key, out var value) >= 0 ? value.Value : 0;
    }

    private sealed class Shutdown : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (!_disposed)
            {
                _disposed = true;
                MFShutdown();
            }
        }
    }
}
