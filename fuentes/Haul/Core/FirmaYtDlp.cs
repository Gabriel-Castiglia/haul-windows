//
//  FirmaYtDlp.cs
//  Haul for Windows: a graphical front end for yt-dlp.
//
//  Copyright (C) 2026 Gabriel Castiglia. Licensed under the GNU GPL, version 2 only.
//  Date: November 30, 2026
//  SPDX-License-Identifier: GPL-2.0-only
//
//  This program is free software: you can redistribute it and/or modify it under the terms of
//  the GNU General Public License, version 2, as published by the Free Software Foundation.
//  It is distributed WITHOUT ANY WARRANTY. See the LICENSE file for details.
//

using System.IO;
using System.Security.Cryptography;

namespace Haul.Core;

// The yt-dlp project's signature of its checksum list (SHA2-256SUMS.sig, an OpenPGP signature made with gpg), checked
// against the project's public key that ships inside Haul (vendor\yt-dlp\public.key, the key the project publishes in
// its repository). Without it, the checksum list proves only that the download was not damaged; with it, that the list
// is the project's own. Windows has no gpg, so the little that is needed is read here: the key's RSA numbers, and a
// version 4 signature of binary data with SHA-256 or SHA-512 (what gpg makes for yt-dlp). Anything else is refused.
public static class FirmaYtDlp
{
    // the two hash algorithms accepted (numbers 8 and 10 in OpenPGP)
    private static readonly HashAlgorithmName Sha2_256 = new("SHA256"), Sha2_512 = new("SHA512");

    // The project's key, as published, from the program's own resources.
    private static readonly Lazy<byte[]?> clave = new(() =>
    {
        using var s = typeof(FirmaYtDlp).Assembly.GetManifestResourceStream("yt-dlp.public.key");
        if (s == null) return null;
        using var r = new StreamReader(s);
        return Desarmar(r.ReadToEnd());
    });

    // Whether "firma" is a valid signature of exactly "datos" by the yt-dlp project's key.
    public static bool Valida(byte[] datos, byte[] firma) => clave.Value is { } k && Valida(datos, firma, k);

    // The same, for a given key (an OpenPGP public key, binary).
    public static bool Valida(byte[] datos, byte[] firma, byte[] claveBinaria)
    {
        try
        {
            var claves = Claves(claveBinaria);
            foreach (var (etiqueta, cuerpo) in Paquetes(firma))
            {
                if (etiqueta != 2) continue;
                if (cuerpo.Length < 6 || cuerpo[0] != 4 || cuerpo[1] != 0x00 || cuerpo[2] != 1) return false;   // v4, binary data, RSA
                HashAlgorithmName algoritmo;
                if (cuerpo[3] == 8) algoritmo = Sha2_256;
                else if (cuerpo[3] == 10) algoritmo = Sha2_512;
                else return false;
                int conHash = (cuerpo[4] << 8) | cuerpo[5];
                int fin = 6 + conHash;                                     // the part the signature covers ends here
                int sinHash = (cuerpo[fin] << 8) | cuerpo[fin + 1];
                var emisor = Emisor(cuerpo.AsSpan(6, conHash)) ?? Emisor(cuerpo.AsSpan(fin + 2, sinHash));
                int p = fin + 2 + sinHash + 2;                             // after the 16 leftmost bits of the hash
                var s = Mpi(cuerpo, ref p);
                // the hash covers the data, the signature's hashed part and a trailer with that part's length
                using var h = IncrementalHash.CreateHash(algoritmo);
                h.AppendData(datos);
                h.AppendData(cuerpo, 0, fin);
                h.AppendData([0x04, 0xFF, (byte)(fin >> 24), (byte)(fin >> 16), (byte)(fin >> 8), (byte)fin]);
                var resumen = h.GetHashAndReset();
                bool bien = false;
                foreach (var (id, rsa) in claves)
                {
                    if (!bien && (emisor == null || emisor.SequenceEqual(id)))
                        bien = rsa.VerifyHash(resumen, s, algoritmo, RSASignaturePadding.Pkcs1);
                    rsa.Dispose();
                }
                return bien;
            }
        }
        catch { /* anything malformed is simply not valid */ }
        return false;
    }

    // The bytes of an ASCII-armored block: the base64 between the header and the checksum line.
    public static byte[] Desarmar(string armado)
    {
        var lineas = armado.Replace("\r", "").Split('\n');
        int i = Array.FindIndex(lineas, l => l.StartsWith("-----BEGIN", StringComparison.Ordinal)) + 1;
        while (i < lineas.Length && lineas[i].Length > 0) i++;              // the header lines end at an empty one
        var b64 = new System.Text.StringBuilder();
        for (i++; i < lineas.Length && !lineas[i].StartsWith('=') && !lineas[i].StartsWith("-----", StringComparison.Ordinal); i++)
            b64.Append(lineas[i].Trim());
        return Convert.FromBase64String(b64.ToString());
    }

    // The packets of an OpenPGP message: tag and body (new and old length formats).
    private static List<(int etiqueta, byte[] cuerpo)> Paquetes(byte[] b)
    {
        var lista = new List<(int, byte[])>();
        int p = 0;
        while (p < b.Length)
        {
            int cabeza = b[p++];
            if ((cabeza & 0x80) == 0) break;
            int etiqueta, largo;
            if ((cabeza & 0x40) != 0)
            {
                etiqueta = cabeza & 0x3F;
                int o = b[p++];
                if (o < 192) largo = o;
                else if (o < 224) largo = ((o - 192) << 8) + b[p++] + 192;
                else if (o == 255) { largo = (b[p] << 24) | (b[p + 1] << 16) | (b[p + 2] << 8) | b[p + 3]; p += 4; }
                else break;                                                 // partial lengths: never used for keys or signatures
            }
            else
            {
                etiqueta = (cabeza >> 2) & 0x0F;
                switch (cabeza & 3)
                {
                    case 0: largo = b[p++]; break;
                    case 1: largo = (b[p] << 8) | b[p + 1]; p += 2; break;
                    case 2: largo = (b[p] << 24) | (b[p + 1] << 16) | (b[p + 2] << 8) | b[p + 3]; p += 4; break;
                    default: largo = b.Length - p; break;
                }
            }
            lista.Add((etiqueta, b.AsSpan(p, largo).ToArray()));
            p += largo;
        }
        return lista;
    }

    // Every RSA key (the primary and its subkeys) with its key ID, the last 8 bytes of its v4 fingerprint.
    private static List<(byte[] id, RSA rsa)> Claves(byte[] clave)
    {
        var lista = new List<(byte[], RSA)>();
        foreach (var (etiqueta, cuerpo) in Paquetes(clave))
        {
            if ((etiqueta != 6 && etiqueta != 14) || cuerpo.Length < 6 || cuerpo[0] != 4 || cuerpo[5] != 1) continue;
            int p = 6;
            var n = Mpi(cuerpo, ref p);
            var e = Mpi(cuerpo, ref p);
            var huella = SHA1.HashData([0x99, (byte)(cuerpo.Length >> 8), (byte)cuerpo.Length, .. cuerpo]);
            var rsa = RSA.Create();
            rsa.ImportParameters(new RSAParameters { Modulus = n, Exponent = e });
            lista.Add((huella[^8..], rsa));
        }
        return lista;
    }

    // The issuer of a signature, from its subpackets: the key ID, or the end of the issuer fingerprint.
    private static byte[]? Emisor(ReadOnlySpan<byte> sub)
    {
        int p = 0;
        while (p < sub.Length)
        {
            int largo = sub[p++];
            if (largo >= 192 && largo < 255) largo = ((largo - 192) << 8) + sub[p++] + 192;
            else if (largo == 255) { largo = (sub[p] << 24) | (sub[p + 1] << 16) | (sub[p + 2] << 8) | sub[p + 3]; p += 4; }
            int tipo = sub[p] & 0x7F;
            if (tipo == 16 && largo == 9) return sub.Slice(p + 1, 8).ToArray();
            if (tipo == 33 && largo == 22) return sub.Slice(p + 2 + 12, 8).ToArray();
            p += largo;
        }
        return null;
    }

    // A multiprecision integer: its length in bits, then its bytes.
    private static byte[] Mpi(byte[] b, ref int p)
    {
        int bits = (b[p] << 8) | b[p + 1];
        int largo = (bits + 7) / 8;
        var valor = b.AsSpan(p + 2, largo).ToArray();
        p += 2 + largo;
        return valor;
    }
}
