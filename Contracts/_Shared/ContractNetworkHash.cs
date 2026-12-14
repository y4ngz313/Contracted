using System;
using System.Security.Cryptography;
using System.Text;

namespace Y4NGZCompany.Contracts._Shared
{
    /// <summary>
    /// The NetworkObject hash of a runtime-built Contracted prefab: the first four bytes, little endian,
    /// of the MD5 of <c>&lt;Contracted plugin GUID&gt;.&lt;scope&gt;.&lt;key&gt;</c>. A host and a client
    /// match a spawned prefab by this value, so a changed seed breaks the join between builds.
    /// Uses the base class library and <c>ModuleHarmonyIds</c> only, so tests\ContractItemHashChecks
    /// links this file and pins the values headless.
    /// </summary>
    internal static class ContractNetworkHash
    {
        internal static uint Compute(string scope, string hashKey)
        {
            uint hash;
            using (MD5 md5 = MD5.Create())
            {
                byte[] bytes = md5.ComputeHash(Encoding.UTF8.GetBytes(Y4NGZCore.Lifecycle.ModuleHarmonyIds.Contracted + "." + scope + "." + hashKey));
                hash = BitConverter.ToUInt32(bytes, 0);
            }

            return hash;
        }
    }
}
