# generate_keys.ps1
# Generates an RSA-2048 key pair for signing mod releases.
#
# Run this ONCE. Then:
#   1. Paste the contents of public_key.xml into the PublicKeyXml constant
#      in IssaPluginUpdaterPatcher.cs and rebuild the patcher.
#   2. Keep private_key.xml SECRET — never commit it or share it.
#      Anyone with the private key can produce signatures your patcher will accept.

$rsa = New-Object System.Security.Cryptography.RSACryptoServiceProvider 2048

$privateKeyXml = $rsa.ToXmlString($true)   # includes private key
$publicKeyXml  = $rsa.ToXmlString($false)  # public key only

$privateKeyXml | Set-Content "private_key.xml" -Encoding UTF8
$publicKeyXml  | Set-Content "public_key.xml"  -Encoding UTF8

Write-Host ""
Write-Host "Keys written:"
Write-Host "  private_key.xml  <-- keep secret, use with sign_release.ps1"
Write-Host "  public_key.xml   <-- paste into PublicKeyXml in IssaPluginUpdaterPatcher.cs"
Write-Host ""
Write-Host "PUBLIC KEY (copy this into the patcher):"
Write-Host $publicKeyXml
