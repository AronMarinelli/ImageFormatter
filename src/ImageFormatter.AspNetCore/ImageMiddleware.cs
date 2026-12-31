using System.Buffers;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.WebUtilities;

namespace ImageFormatter.AspNetCore;

internal sealed class ImageMiddleware(RequestDelegate next, Settings settings)
{
    private const int SliceSize = 65536;

    public async Task InvokeAsync(HttpContext context)
    {
        try
        {
            await HandleAsync(context, context.RequestAborted).ConfigureAwait(false);
        }
        catch (IOException ex) when (context.RequestAborted.IsCancellationRequested)
        {
            // The middleware for request timeouts turns only this exception into its own response.
            throw new OperationCanceledException(ex.Message, ex, context.RequestAborted);
        }
        catch (ImageSourceException ex)
        {
            settings.SourceFailed(context.Request.Path, ex.InnerException!);
            if (context.Response.HasStarted)
            {
                context.Abort();
                return;
            }
            context.Response.Clear();
            context.Response.OnStarting(() =>
            {
                context.Response.Headers.CacheControl = "no-store";
                return Task.CompletedTask;
            });
            await ErrorAsync(context, 500, "The image source is unavailable.").ConfigureAwait(false);
        }
    }

    private async Task HandleAsync(HttpContext context, CancellationToken token)
    {
        var request = context.Request;
        var response = context.Response;
        if (!HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method))
        {
            await next(context).ConfigureAwait(false);
            return;
        }
        if (settings.Find(request.Path) is not var (prefix, path))
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        var pairs = new List<KeyValuePair<string, string>>();
        foreach (var pair in new QueryStringEnumerable(request.QueryString.Value))
        {
            pairs.Add(new(pair.DecodeName().ToString(), pair.DecodeValue().ToString()));
        }
        var options = settings.Options;
        bool exempt = options.Signatures == SignatureMode.ExceptBarePreset && pairs.Count == 1
            && pairs[0].Value.Length != 0 && settings.IsPreset(pairs[0].Key);
        if (options.Signatures != SignatureMode.Off && !exempt && !settings.Signer!.Verify(Target(context)))
        {
            await ErrorAsync(context, 403, "A valid signature is required.").ConfigureAwait(false);
            return;
        }
        if (!settings.Parser.TryParse(pairs, out var image, out var error))
        {
            await ErrorAsync(context, error.Kind == RequestErrorKind.Invalid ? 400 : 403, error.Message).ConfigureAwait(false);
            return;
        }
        bool valid = path.Length > 0 && path.Split('/').All(FolderImageSource.ValidSegment);
        var key = settings.Cache.CreateKey(settings.Place(prefix, path), image.IsOriginal ? image.CacheKey : image.CacheKey + settings.EncoderKey);
        var headers = response.Headers;
        var result = valid
            ? await settings.Service.GetAsync(settings.Sources[prefix], path, key, image, token).ConfigureAwait(false)
            : new Picture(Failure.Missing);
        switch (result.Failure)
        {
            case Failure.None:
                if (result.Fallback != Failure.None)
                {
                    settings.Warn(key, request.Path, result.Fallback);
                }
                break;
            case Failure.Missing:
                if (options.MissingImagePath is { } url && !string.Equals(request.Path.Value, url, StringComparison.Ordinal) &&
                    !settings.Service.Refuses(url, image))
                {
                    var location = request.PathBase.ToUriComponent() + Escape(url) + request.QueryString.ToUriComponent();
                    if (options.Signatures != SignatureMode.Off)
                    {
                        try
                        {
                            location = settings.Signer!.Sign(location);
                        }
                        catch (ArgumentException)
                        {
                            await ErrorAsync(context, 400, "The query cannot be signed.").ConfigureAwait(false);
                            return;
                        }
                    }
                    // A host can take PathBase from a header of its proxy.
                    if (!RedirectHttpResult.IsLocalUrl(location))
                    {
                        await ErrorAsync(context, 400, "The address is not on this host.").ConfigureAwait(false);
                        return;
                    }
                    headers.CacheControl = "no-store";
                    headers.XContentTypeOptions = "nosniff";
                    response.Redirect(location);
                    response.ContentLength = 0;
                    return;
                }
                var field = options.Placeholder;
                if (!field.Enabled)
                {
                    await next(context).ConfigureAwait(false);
                    return;
                }
                var drawing = image with { IsOriginal = false, Enlarge = true, Background = image.Background ?? CssColor.Parse(field.Background) };
                if (!settings.Parser.TryGetOutput(drawing, field.Width, field.Height, ImageFileFormat.Png, out var layout, out error))
                {
                    await ErrorAsync(context, 400, error.Message).ConfigureAwait(false);
                    return;
                }
                var variant = FormattableString.Invariant(
                    $"v1:{layout.Width}:{layout.Height}:{layout.Format}:{layout.Background.Hex}:{CssColor.Parse(field.TextColor)?.Hex}{settings.EncoderKey}:{field.Text}");
                var drawingKey = settings.Cache.CreateKey("placeholder", variant);
                result = await settings.Service.GetOrCreateAsync(drawingKey, settings.Conversion.EstimateDrawing(layout),
                    ct => Task.FromResult(settings.Conversion.TryDraw(layout, ct) is { } bytes
                        ? new Picture(Format: layout.Format, Bytes: bytes, Generated: true) : new Picture(Failure.Memory)), token).ConfigureAwait(false);
                if (result.Failure != Failure.None)
                {
                    settings.Warn(drawingKey, "The placeholder", result.Failure);
                    await next(context).ConfigureAwait(false);
                    return;
                }
                response.StatusCode = 404;
                break;
            case Failure.Bare:
                await ErrorAsync(context, 403, "An address without parameters is not permitted.").ConfigureAwait(false);
                return;
            case Failure.Unsupported:
                if (options.UnsupportedFiles == UnsupportedFilePolicy.NextMiddleware)
                {
                    await next(context).ConfigureAwait(false);
                    return;
                }
                await ErrorAsync(context, 404, "The image format is unsupported.").ConfigureAwait(false);
                return;
            case Failure.Size:
                await ErrorAsync(context, 400, result.Message!).ConfigureAwait(false);
                return;
            case Failure.Damaged:
                settings.Warn(key, request.Path, result.Failure);
                await ErrorAsync(context, 422, "The image is damaged.").ConfigureAwait(false);
                return;
            case Failure.Memory:
                settings.Warn(key, request.Path, result.Failure);
                await ErrorAsync(context, 422, "The image needs more working memory than allowed.").ConfigureAwait(false);
                return;
            case Failure.Limit:
                await ErrorAsync(context, 422, result.Message ?? "The original exceeds a configured limit.").ConfigureAwait(false);
                return;
        }

        try
        {
            await SendAsync(context, result, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (result.Stream != null && !token.IsCancellationRequested)
        {
            throw new ImageSourceException(ex);
        }
    }

    private async Task SendAsync(HttpContext context, Picture result, CancellationToken token)
    {
        await using var _ = result.ConfigureAwait(false);
        var response = context.Response;
        var headers = response.Headers;
        var stream = result.Stream;
        headers.XContentTypeOptions = "nosniff";
        headers.CacheControl = response.StatusCode == 404 ? "no-store"
            : result.Fallback != Failure.None ? settings.FailedCacheControl : settings.Options.CacheControl;
        if (result.Type != null && settings.Options.PassThroughContentSecurityPolicy is { } policy)
        {
            headers.ContentSecurityPolicy = policy;
        }
        if (response.StatusCode != 404 && result.Hash != null)
        {
            string tag = $"\"{result.Hash}\"";
            headers.ETag = tag;
            if (context.Request.GetTypedHeaders().IfNoneMatch?.Any(known => known.Tag.Equals(tag, StringComparison.Ordinal)) == true)
            {
                response.StatusCode = 304;
                return;
            }
        }
        response.ContentType = result.Type ?? "image/" + result.Format!.Value.ToString().ToLowerInvariant();
        response.ContentLength = result.Stored?.Length ?? (stream == null ? result.Bytes!.Length : stream.Length);
        if (HttpMethods.IsHead(context.Request.Method))
        {
            return;
        }
        if (stream?.Length is long length)
        {
            await CopyAsync(stream.Content, result.Bytes!, length, response.Body, token).ConfigureAwait(false);
            return;
        }
        if (result.Stored?.File is { } file)
        {
            await file.CopyToAsync(response.Body, SliceSize, token).ConfigureAwait(false);
            return;
        }
        // The server copies each write as a whole, however slowly the visitor receives it.
        for (int offset = 0; offset < result.Bytes!.Length; offset += SliceSize)
        {
            await response.Body.WriteAsync(result.Bytes.AsMemory(offset, Math.Min(SliceSize, result.Bytes.Length - offset)), token)
                .ConfigureAwait(false);
        }
        if (stream != null)
        {
            await stream.Content.CopyToAsync(response.Body, SliceSize, token).ConfigureAwait(false);
        }
    }

    private static async Task CopyAsync(Stream source, ReadOnlyMemory<byte> start, long length, Stream destination,
        CancellationToken token)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(SliceSize);
        try
        {
            start.CopyTo(buffer);
            int held = start.Length;
            long total = held;
            int read;
            while ((read = await source.ReadAsync(buffer.AsMemory(held), token).ConfigureAwait(false)) != 0)
            {
                held += read;
                total += read;
                if (total > length)
                {
                    throw ImageSourceException.WrongLength();
                }
                // The last byte completes the response, so it waits until the source has ended there.
                await destination.WriteAsync(buffer.AsMemory(0, held - 1), token).ConfigureAwait(false);
                buffer[0] = buffer[held - 1];
                held = 1;
            }
            if (total != length)
            {
                throw ImageSourceException.WrongLength();
            }
            await destination.WriteAsync(buffer.AsMemory(0, held), token).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    // PathString keeps an existing escape, so a literal percent sign would be decoded once too often.
    private static string Escape(string path) => string.Join('/', path.Split('/').Select(Uri.EscapeDataString));

    private static string Target(HttpContext context)
    {
        var raw = context.Features.Get<IHttpRequestFeature>()?.RawTarget;
        var request = context.Request;
        if (string.IsNullOrEmpty(raw))
        {
            return request.PathBase.Add(request.Path).ToUriComponent() + request.QueryString.ToUriComponent();
        }
        if (raw.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || raw.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            int start = raw.IndexOfAny(['/', '?'], raw.IndexOf("://", StringComparison.Ordinal) + 3);
            return start < 0 ? "/" : raw[start] == '?' ? "/" + raw[start..] : raw[start..];
        }
        return raw;
    }

    private static Task ErrorAsync(HttpContext context, int status, string message)
    {
        var response = context.Response;
        response.StatusCode = status;
        response.Headers.CacheControl = "no-store";
        response.Headers.XContentTypeOptions = "nosniff";
        response.ContentType = "text/plain; charset=utf-8";
        response.ContentLength = Encoding.UTF8.GetByteCount(message);
        return HttpMethods.IsHead(context.Request.Method) ? Task.CompletedTask : response.WriteAsync(message, context.RequestAborted);
    }
}
