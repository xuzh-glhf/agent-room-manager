using System.IO;
using System.Linq;
using System.Security.Cryptography.X509Certificates;

namespace AgentRoom
{
    internal sealed partial class CodexBridge
    {
        static X509Certificate2 Certificate(string thumbprint)
        {
            using (var store = new X509Store(StoreName.My, StoreLocation.CurrentUser))
            {
                store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
                var certificate = store.Certificates.Find(X509FindType.FindByThumbprint, thumbprint, false)
                    .Cast<X509Certificate2>().Single();
                if (!certificate.HasPrivateKey || !ValidDate(certificate)) throw new InvalidDataException();
                return certificate;
            }
        }
    }
}
