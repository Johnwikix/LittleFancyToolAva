using System.Text.Json.Serialization;

namespace FancyToolAva.Models.ViewStates;

public sealed record ViewStatesRoot
{
    public SymmetricEncryptionViewState? SymmetricView { get; set; }
    public AsymmetricEncryptionViewState? AsymmetricView { get; set; }
    public HashEncryptionViewState? HashView { get; set; }
    public Base64ViewState? Base64View { get; set; }
    public SerialPortViewState? SerialPortView { get; set; }
    public TcpServerViewState? TcpServerView { get; set; }
    public UdpViewState? UdpView { get; set; }
    public FileEncryptionViewState? FileEncryptionView { get; set; }
    public FolderCompareViewState? FolderCompareView { get; set; }
    public ImageConvertViewState? ImageConvertView { get; set; }
    public VideoTranscodeViewState? VideoTranscodeView { get; set; }
    public AudioConvertViewState? AudioConvertView { get; set; }

    internal bool HasToolInputs() =>
        SymmetricView?.AlgoStates?.Values.Any(s => s != null &&
            (!string.IsNullOrEmpty(s.Key) || !string.IsNullOrEmpty(s.Iv) ||
             !string.IsNullOrEmpty(s.InputText) || !string.IsNullOrEmpty(s.OutputText))) == true ||
        AsymmetricView?.AlgoStates?.Values.Any(s => s != null &&
            (!string.IsNullOrEmpty(s.PrivateKey) || !string.IsNullOrEmpty(s.PublicKey) ||
             !string.IsNullOrEmpty(s.InputText) || !string.IsNullOrEmpty(s.OutputText))) == true ||
        HashView?.AlgoStates?.Values.Any(s => s != null &&
            (!string.IsNullOrEmpty(s.InputText) || !string.IsNullOrEmpty(s.OutputText))) == true ||
        !string.IsNullOrEmpty(Base64View?.InputText) || CommunicationTextLength() != 0;

    private long CommunicationTextLength() =>
        (long)(SerialPortView?.SendText?.Length ?? 0) + (TcpServerView?.SendText?.Length ?? 0) +
        (UdpView?.SendText?.Length ?? 0) +
        (SerialPortView?.Sessions?.Sum(s => (long)(s?.SendText?.Length ?? 0)) ?? 0) +
        (TcpServerView?.Sessions?.Sum(s => (long)(s?.SendText?.Length ?? 0)) ?? 0) +
        (UdpView?.Sessions?.Sum(s => (long)(s?.SendText?.Length ?? 0)) ?? 0);

    internal long ToolTextLength() =>
        CommunicationTextLength() + (Base64View?.InputText?.Length ?? 0) +
        (SymmetricView?.AlgoStates?.Values.Sum(s => (long)(s?.InputText?.Length ?? 0) + (s?.OutputText?.Length ?? 0)) ?? 0) +
        (AsymmetricView?.AlgoStates?.Values.Sum(s => (long)(s?.InputText?.Length ?? 0) + (s?.OutputText?.Length ?? 0)) ?? 0) +
        (HashView?.AlgoStates?.Values.Sum(s => (long)(s?.InputText?.Length ?? 0) + (s?.OutputText?.Length ?? 0)) ?? 0);

    // 不修改会话中的字典和对象，保存偏好后仍可继续编辑或切换算法。
    internal ViewStatesRoot WithoutToolInputs(bool keepKeys = false) => this with
    {
        SymmetricView = SymmetricView is not { } symmetric ? null : new()
        {
            AlgorithmIndex = symmetric.AlgorithmIndex,
            AlgoStates = symmetric.AlgoStates?.Where(x => x.Value != null).ToDictionary(x => x.Key,
                x => keepKeys ? x.Value with { InputText = "", OutputText = "" }
                    : x.Value with { Key = "", Iv = "", InputText = "", OutputText = "" }) ?? []
        },
        AsymmetricView = AsymmetricView is not { } asymmetric ? null : new()
        {
            AlgorithmIndex = asymmetric.AlgorithmIndex,
            AlgoStates = asymmetric.AlgoStates?.Where(x => x.Value != null).ToDictionary(x => x.Key,
                x => keepKeys ? x.Value with { InputText = "", OutputText = "" }
                    : x.Value with { PublicKey = "", PrivateKey = "", InputText = "", OutputText = "" }) ?? []
        },
        HashView = HashView is not { } hash ? null : new()
        {
            AlgorithmIndex = hash.AlgorithmIndex,
            AlgoStates = hash.AlgoStates?.Where(x => x.Value != null).ToDictionary(x => x.Key,
                x => x.Value with { InputText = "", OutputText = "" }) ?? []
        },
        SerialPortView = SerialPortView is not { } serial ? null : serial with
        {
            SendText = "",
            Sessions = serial.Sessions?.Where(s => s != null).Select(s => s with { SendText = "" }).ToList() ?? []
        },
        TcpServerView = TcpServerView is not { } tcp ? null : tcp with
        {
            SendText = "",
            Sessions = tcp.Sessions?.Where(s => s != null).Select(s => s with { SendText = "" }).ToList() ?? []
        },
        UdpView = UdpView is not { } udp ? null : udp with
        {
            SendText = "",
            Sessions = udp.Sessions?.Where(s => s != null).Select(s => s with { SendText = "" }).ToList() ?? []
        },
        Base64View = null
    };
}

[JsonSourceGenerationOptions(WriteIndented = true, MaxDepth = 64)]
[JsonSerializable(typeof(ViewStatesRoot))]
[JsonSerializable(typeof(SymmetricCipherViewState))]
[JsonSerializable(typeof(SymmetricEncryptionViewState))]
[JsonSerializable(typeof(AsymmetricCipherViewState))]
[JsonSerializable(typeof(AsymmetricEncryptionViewState))]
[JsonSerializable(typeof(HashViewState))]
[JsonSerializable(typeof(HashEncryptionViewState))]
[JsonSerializable(typeof(Base64ViewState))]
[JsonSerializable(typeof(SerialPortViewState))]
[JsonSerializable(typeof(TcpServerViewState))]
[JsonSerializable(typeof(TcpSessionViewState))]
[JsonSerializable(typeof(UdpViewState))]
[JsonSerializable(typeof(UdpSessionViewState))]
[JsonSerializable(typeof(FileEncryptionViewState))]
[JsonSerializable(typeof(KeyIvDto))]
[JsonSerializable(typeof(FolderCompareViewState))]
[JsonSerializable(typeof(ImageConvertViewState))]
[JsonSerializable(typeof(VideoTranscodeViewState))]
[JsonSerializable(typeof(AudioConvertViewState))]
internal partial class ViewStatesJsonContext : JsonSerializerContext
{
}