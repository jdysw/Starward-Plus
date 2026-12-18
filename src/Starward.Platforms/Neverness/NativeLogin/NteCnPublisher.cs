using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;

namespace Nte.Login;

// Read the signer from the successful WinVerifyTrust operation itself. An embedded
// certificate alone does not prove that it signed the file Windows just verified.
internal static unsafe partial class NteCnPublisher
{
    private const string Organization = "Perfect World (Beijing) Software Technology Development Co Ltd";
    private const string CompanyId = "91110108318094211Y";

    internal static bool Verify(string path)
    {
        Guid action = new("00AAC56B-CD44-11D0-8CC2-00C04FC295EE");
        fixed (char* name = path)
        {
            FileInfoNative file = new() { Size = (uint)sizeof(FileInfoNative), Path = name };
            TrustData data = new()
            {
                Size = (uint)sizeof(TrustData), UiChoice = 2, UnionChoice = 1, File = &file,
                StateAction = 1, Flags = 0x1000 | 0x80 // cached retrieval, check chain excluding root
            };
            try
            {
                if (WinVerifyTrust(-1, &action, &data) != 0 || data.State == 0) return false;
                nint provider = WTHelperProvDataFromStateData(data.State);
                if (provider == 0) return false;
                nint signer = WTHelperGetProvSignerFromChain(provider, 0, 0, 0);
                if (signer == 0) return false;
                ProviderCertificate* leaf = WTHelperGetProvCertFromChain(signer, 0);
                if (leaf == null || leaf->Context == null) return false;
                CertificateContext* context = leaf->Context;
                using var certificate = X509CertificateLoader.LoadCertificate(
                    new ReadOnlySpan<byte>(context->Encoded, checked((int)context->Length)));
                bool organization = false, company = false;
                foreach (var field in certificate.SubjectName.EnumerateRelativeDistinguishedNames())
                {
                    if (field.HasMultipleElements) continue;
                    switch (field.GetSingleElementType().Value)
                    {
                        case "2.5.4.10": organization = field.GetSingleElementValue() == Organization; break;
                        case "2.5.4.5": company = field.GetSingleElementValue() == CompanyId; break;
                    }
                }
                return organization && company;
            }
            finally
            {
                if (data.State != 0)
                {
                    data.StateAction = 2;
                    _ = WinVerifyTrust(-1, &action, &data);
                }
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInfoNative { public uint Size; public char* Path; public nint Handle, Subject; }
    [StructLayout(LayoutKind.Sequential)]
    private struct TrustData
    {
        public uint Size;
        public nint Policy, Sip;
        public uint UiChoice, Revocation, UnionChoice;
        public FileInfoNative* File;
        public uint StateAction;
        public nint State, Url;
        public uint Flags, UiContext;
        public nint SignatureSettings;
    }
    // Only the initial fields of the provider-owned structures are accessed.
    [StructLayout(LayoutKind.Sequential)]
    private struct ProviderCertificate { public uint Size; public CertificateContext* Context; }
    [StructLayout(LayoutKind.Sequential)]
    private struct CertificateContext { public uint Encoding; public byte* Encoded; public uint Length; }

    [LibraryImport("wintrust.dll")]
    private static partial int WinVerifyTrust(nint window, Guid* action, TrustData* data);
    [LibraryImport("wintrust.dll")]
    private static partial nint WTHelperProvDataFromStateData(nint state);
    [LibraryImport("wintrust.dll")]
    private static partial nint WTHelperGetProvSignerFromChain(nint provider, uint index, int counter, uint counterIndex);
    [LibraryImport("wintrust.dll")]
    private static partial ProviderCertificate* WTHelperGetProvCertFromChain(nint signer, uint index);
}
