using System.IO;
using System.Security.Cryptography.X509Certificates;

namespace AgentRoom
{
    // Only compiled into the test-only loopback client. Nothing is imported
    // into the user's certificate store or trusted as a root certificate.
    internal sealed partial class CodexBridge
    {
        static X509Certificate2 Certificate(string thumbprint)
        {
            if (thumbprint != "test-only") throw new InvalidDataException();
            return new X509Certificate2(Path.Combine(Path.GetDirectoryName(Paths.Registry), "fixture.pfx"), "temporary");
        }
    }
}
