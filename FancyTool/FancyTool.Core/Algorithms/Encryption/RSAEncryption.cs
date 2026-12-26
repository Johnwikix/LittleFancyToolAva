using FancyToolAva.Utils;
using System.Security.Cryptography;
using System.Text;

namespace FancyToolAva.Algorithms.Encryption
{
    public class RSAEncryption : IEncryptionAsymmetric
    {
        public string Encrypt(string input, string publicKey = null, string paddingMode = "Pkcs1", int keyLength = 2048)
        {
            using (RSA rsa = RSA.Create())
            {
                rsa.ImportFromPem(publicKey);
                RSAEncryptionPadding padding = GetRSAEncryptionPadding(paddingMode);
                byte[] dataToEncrypt = Encoding.UTF8.GetBytes(input);
                byte[] encryptedData = rsa.Encrypt(dataToEncrypt, padding);
                return Convert.ToBase64String(encryptedData);
            }
        }

        public string Decrypt(string input, string privateKey = null, string paddingMode = "Pkcs1", int keyLength = 2048)
        {
            using (RSA rsa = RSA.Create())
            {
                rsa.ImportFromPem(privateKey);
                RSAEncryptionPadding padding = GetRSAEncryptionPadding(paddingMode);
                byte[] encryptedData = Convert.FromBase64String(input);
                byte[] decryptedData = rsa.Decrypt(encryptedData, padding);
                return Encoding.UTF8.GetString(decryptedData);
            }
        }

        public (string publicKey, string privateKey) GenerateKeyPair(int keyLength = 2048, string keyFormat = "PKCS#8")
        {
            using (RSA rsa = RSA.Create(keyLength))
            {
                string privateKeyPem = ExportPrivateKey(rsa, keyFormat);
                string publicKeyPem = ExportPublicKey(rsa, keyFormat);
                return (publicKeyPem, privateKeyPem);
            }
        }

        private static string ExportPrivateKey(RSA rsa, string keyFormat)
        {
            if (keyFormat == "PKCS#8")
            {
                return rsa.ExportPkcs8PrivateKeyPem();
            }
            else if (keyFormat == "PKCS#1")
            {
                return rsa.ExportRSAPrivateKeyPem();
            }
            else
            {
                throw new ArgumentException("Unsupported private key format", nameof(keyFormat));
            }
        }

        private static string ExportPublicKey(RSA rsa, string keyFormat)
        {
            if (keyFormat == "PKCS#1")
            {
                return rsa.ExportRSAPublicKeyPem();
            }
            else if (keyFormat == "PKCS#8")
            {
                return rsa.ExportSubjectPublicKeyInfoPem();
            }
            else
            {
                throw new ArgumentException("Unsupported public key format", nameof(keyFormat));
            }
        }

        private RSAEncryptionPadding GetRSAEncryptionPadding(string paddingMode)
        {
            switch (paddingMode)
            {
                case "Pkcs1":
                    return RSAEncryptionPadding.Pkcs1;
                case "OaepSHA1":
                    return RSAEncryptionPadding.OaepSHA1;
                case "OaepSHA256":
                    return RSAEncryptionPadding.OaepSHA256;
                case "OaepSHA384":
                    return RSAEncryptionPadding.OaepSHA384;
                case "OaepSHA512":
                    return RSAEncryptionPadding.OaepSHA512;
                default:
                    throw new NotSupportedException($"Unsupported RSA padding: {paddingMode}");
            }
        }

        public Task EncryptFileAsync(string inputFilePath, string outputFilePath, string publicKey, int keyLength) =>
            EncryptFileAsync(inputFilePath, outputFilePath, publicKey, keyLength, CancellationToken.None, overwrite: true);

        public Task DecryptFileAsync(string inputFilePath, string outputFilePath, string privateKey, int keyLength) =>
            DecryptFileAsync(inputFilePath, outputFilePath, privateKey, keyLength, CancellationToken.None, overwrite: true);

        public Task EncryptFileAsync(string inputFilePath, string outputFilePath, string publicKey, int keyLength,
            CancellationToken cancellationToken, bool overwrite) =>
            ProcessFileAsync(inputFilePath, outputFilePath, publicKey, true, cancellationToken, overwrite);

        public Task DecryptFileAsync(string inputFilePath, string outputFilePath, string privateKey, int keyLength,
            CancellationToken cancellationToken, bool overwrite) =>
            ProcessFileAsync(inputFilePath, outputFilePath, privateKey, false, cancellationToken, overwrite);

        private static async Task ProcessFileAsync(string inputPath, string outputPath, string key, bool encrypt,
            CancellationToken ct, bool overwrite)
        {
            ct.ThrowIfCancellationRequested();
            AtomicOutputFile.EnsureDifferentPaths(inputPath, outputPath);
            using var rsa = RSA.Create();
            rsa.ImportFromPem(key);
            // 保留原有分块格式，按实际导入的密钥确定块大小。短读不等于到达块或文件末尾。
            int keySizeBytes = rsa.KeySize / 8;
            byte[] inputBytes = new byte[encrypt ? keySizeBytes - 11 : keySizeBytes];
            byte[] outputBytes = new byte[keySizeBytes];
            await using var input = new FileStream(inputPath, FileMode.Open, FileAccess.Read, FileShare.Read,
                64 * 1024, FileOptions.SequentialScan | FileOptions.Asynchronous);
            using var destination = new AtomicOutputFile(outputPath, privateFile: !encrypt);
            await using (var output = new FileStream(destination.TemporaryPath, FileMode.Truncate, FileAccess.Write,
                FileShare.None, 64 * 1024, FileOptions.Asynchronous))
            {
                while (true)
                {
                    int count = await input.ReadAtLeastAsync(inputBytes, inputBytes.Length, throwOnEndOfStream: false, ct)
                        .ConfigureAwait(false);
                    if (count == 0) break;
                    ct.ThrowIfCancellationRequested();
                    int written = encrypt
                        ? rsa.Encrypt(inputBytes.AsSpan(0, count), outputBytes, RSAEncryptionPadding.Pkcs1)
                        : rsa.Decrypt(inputBytes.AsSpan(0, count), outputBytes, RSAEncryptionPadding.Pkcs1);
                    await output.WriteAsync(outputBytes.AsMemory(0, written), ct).ConfigureAwait(false);
                }
            }
            destination.Commit(ct, overwrite);
        }
    }
}
