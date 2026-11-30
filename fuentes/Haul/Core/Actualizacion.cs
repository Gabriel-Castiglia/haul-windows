//
//  Actualizacion.cs
//  Haul for Windows: a graphical front end for yt-dlp.
//
//  Copyright (C) 2026 Gabriel Castiglia. Licensed under the GNU GPL, version 2 only.
//  Date: November 20, 2026
//  SPDX-License-Identifier: GPL-2.0-only
//
//  This program is free software: you can redistribute it and/or modify it under the terms of
//  the GNU General Public License, version 2, as published by the Free Software Foundation.
//  It is distributed WITHOUT ANY WARRANTY. See the LICENSE file for details.
//

using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

namespace Haul.Core;

// What Haul and yt-dlp share to update themselves from a GitHub release: the latest release and its files, the
// comparison of version numbers, the hash of one file in a checksum list, and a download that is checked against
// that hash before anything else can use it. A file that does not match is deleted and never run.
public static class Actualizacion
{
    // A published release: its tag ("v1.7.0", "2026.09.30"), its page and its files (name → download address).
    public sealed record Lanzamiento(string Etiqueta, string? Pagina, IReadOnlyDictionary<string, string> Archivos)
    {
        public string? Archivo(string nombre) =>
            Archivos.FirstOrDefault(a => string.Equals(a.Key, nombre, StringComparison.OrdinalIgnoreCase)).Value;
    }

    // A version number with its missing parts as zero ("1.7" → 1.7.0.0), so "1.7" and "1.7.0" are the same
    // version; null if the text is not a version. A leading "v" is ignored.
    public static Version? Normalizar(string? texto)
    {
        if (!Version.TryParse((texto ?? "").Trim().TrimStart('v', 'V'), out var v)) return null;
        return new Version(v.Major, v.Minor, Math.Max(0, v.Build), Math.Max(0, v.Revision));
    }

    // Whether a published tag is newer than the version in use (the IsNewer of the other apps of the author).
    // Anything that is not a version number is never newer.
    public static bool EsMasNueva(string? etiqueta, string? mia) =>
        Normalizar(etiqueta) is { } a && Normalizar(mia) is { } b && a > b;

    // The hash of one file in a checksum list, one "hash  name" or "hash *name" per line (the format of
    // sha256sum, used by Haul's SHA256SUMS.txt and yt-dlp's SHA2-256SUMS); null if the file is not listed.
    // The HashFor of the other apps of the author.
    public static string? HashDe(string sumas, string nombre)
    {
        foreach (var crudo in sumas.Split('\n'))
        {
            var linea = crudo.Trim();
            int espacio = linea.IndexOfAny([' ', '\t']);
            if (espacio != 64 || !linea[..64].All(Uri.IsHexDigit)) continue;
            var archivo = linea[espacio..].Trim().TrimStart('*');
            if (string.Equals(archivo, nombre, StringComparison.OrdinalIgnoreCase)) return linea[..64].ToLowerInvariant();
        }
        return null;
    }

    // Reads the answer of GitHub's "latest release" API.
    public static Lanzamiento Leer(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var raiz = doc.RootElement;
        var etiqueta = raiz.GetProperty("tag_name").GetString() ?? "";
        var pagina = raiz.TryGetProperty("html_url", out var h) && h.ValueKind == JsonValueKind.String ? h.GetString() : null;
        var archivos = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (raiz.TryGetProperty("assets", out var lista) && lista.ValueKind == JsonValueKind.Array)
            foreach (var a in lista.EnumerateArray())
                if (a.TryGetProperty("name", out var n) && n.GetString() is { Length: > 0 } nombre
                    && a.TryGetProperty("browser_download_url", out var u) && u.GetString() is { Length: > 0 } url)
                    archivos[nombre] = url;
        return new Lanzamiento(etiqueta, pagina, archivos);
    }

    public static HttpClient Cliente(TimeSpan espera)
    {
        var http = new HttpClient { Timeout = espera };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Haul/" + Herramientas.VersionHaul);
        return http;
    }

    // The latest release of a GitHub repository ("owner/name"); throws if GitHub cannot be reached.
    public static async Task<Lanzamiento> UltimoAsync(string repositorio)
    {
        using var http = Cliente(TimeSpan.FromSeconds(15));
        http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return Leer(await http.GetStringAsync($"https://api.github.com/repos/{repositorio}/releases/latest"));
    }

    // The SHA-256 of a file, in lower-case hexadecimal.
    public static string Sha256(string ruta)
    {
        using var f = File.OpenRead(ruta);
        return Convert.ToHexString(SHA256.HashData(f)).ToLowerInvariant();
    }

    // Keeps the file only if its hash is the expected one; otherwise deletes it. Returns whether it matched.
    public static bool Verificar(string ruta, string esperado)
    {
        bool bien;
        try { bien = string.Equals(Sha256(ruta), esperado, StringComparison.OrdinalIgnoreCase); }
        catch { bien = false; }
        if (!bien) try { File.Delete(ruta); } catch { /* already gone */ }
        return bien;
    }

    // Opens the file for reading without sharing write or delete access, and keeps it open only if its hash is the
    // expected one; otherwise deletes it and returns null. While the stream is open no other program can change,
    // replace or delete the file, but it can still be read and run.
    public static FileStream? AbrirVerificado(string ruta, string esperado)
    {
        FileStream? f = null;
        try
        {
            f = new FileStream(ruta, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (string.Equals(Convert.ToHexString(SHA256.HashData(f)), esperado, StringComparison.OrdinalIgnoreCase))
            {
                f.Position = 0;
                return f;
            }
        }
        catch { /* missing or unreadable: not verified */ }
        f?.Dispose();
        try { File.Delete(ruta); } catch { /* already gone */ }
        return null;
    }

    // Downloads one file of a release to "ruta" after reading its hash from the release's checksum list, and
    // checks it. Throws, leaving no file behind, if the list does not name it or the hash does not match.
    // "progreso" receives the percentage, or -1 when the size is unknown. Returns the expected hash, so the file can be
    // checked again right before it is used. The list must carry its signature, checked before anything is downloaded:
    // "urlFirma", the author's (Haul's own releases), or "urlFirmaYtDlp", the yt-dlp project's (FirmaYtDlp); a list it
    // does not validate throws.
    public static async Task<string> DescargarVerificadoAsync(string url, string urlSumas, string nombre, string ruta, IProgress<int>? progreso,
                                                              string? urlFirma = null, string? urlFirmaYtDlp = null)
    {
        using var http = Cliente(TimeSpan.FromMinutes(15));
        var bytesSumas = await http.GetByteArrayAsync(urlSumas);
        if (urlFirma != null && !ReleaseSignature.Valid(bytesSumas, await http.GetStringAsync(urlFirma)))
            throw new InvalidDataException(Loc.T("BadSignature"));
        if (urlFirmaYtDlp != null && !FirmaYtDlp.Valida(bytesSumas, await http.GetByteArrayAsync(urlFirmaYtDlp)))
            throw new InvalidDataException(Loc.T("YtDlpBadSignature"));
        if (urlFirma == null && urlFirmaYtDlp == null)
            throw new InvalidDataException(Loc.T("BadSignature"));     // an unsigned list is never trusted
        var esperado = HashDe(System.Text.Encoding.UTF8.GetString(bytesSumas), nombre)
                       ?? throw new InvalidDataException(Loc.T("NotInChecksums", nombre));
        Directory.CreateDirectory(Path.GetDirectoryName(ruta)!);
        try
        {
            await BajarAsync(http, url, ruta, progreso);
        }
        catch
        {
            try { File.Delete(ruta); } catch { /* nothing was written */ }
            throw;
        }
        if (!Verificar(ruta, esperado))
            throw new InvalidDataException(Loc.T("ChecksumMismatch", nombre));
        return esperado;
    }

    // Downloads a file that carries the author's own signature ("urlFirma", over its bytes) and checks it. Throws,
    // leaving no file behind, if the signature does not validate it. Returns the file's hash, so it can be checked
    // again right before it is used.
    public static async Task<string> DescargarFirmadoAsync(string url, string urlFirma, string ruta, IProgress<int>? progreso)
    {
        using var http = Cliente(TimeSpan.FromMinutes(15));
        var firma = await http.GetStringAsync(urlFirma);       // first: without it nothing is downloaded
        Directory.CreateDirectory(Path.GetDirectoryName(ruta)!);
        try
        {
            await BajarAsync(http, url, ruta, progreso);
            if (!ReleaseSignature.Valid(await File.ReadAllBytesAsync(ruta), firma))
                throw new InvalidDataException(Loc.T("BadSignature"));
            return Sha256(ruta);
        }
        catch
        {
            try { File.Delete(ruta); } catch { /* nothing was written */ }
            throw;
        }
    }

    private static async Task BajarAsync(HttpClient http, string url, string ruta, IProgress<int>? progreso)
    {
        using (var respuesta = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead))
        {
            respuesta.EnsureSuccessStatusCode();
            long total = respuesta.Content.Headers.ContentLength ?? -1, hecho = 0;
            await using var entrada = await respuesta.Content.ReadAsStreamAsync();
            await using var salida = new FileStream(ruta, FileMode.Create, FileAccess.Write, FileShare.None);
            var buffer = new byte[81920];
            int n, ultimo = -2;
            while ((n = await entrada.ReadAsync(buffer)) > 0)
            {
                await salida.WriteAsync(buffer.AsMemory(0, n));
                hecho += n;
                int pct = total > 0 ? (int)(hecho * 100 / total) : -1;
                if (pct != ultimo) { ultimo = pct; progreso?.Report(pct); }
            }
        }
    }
}
