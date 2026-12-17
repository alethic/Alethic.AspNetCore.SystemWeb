<%@ WebHandler Language="C#" Class="UploadHandler" %>

using System;
using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using System.Threading.Tasks;
using System.Web;

/// <summary>
/// Reads the request's body as its query says: how, and size bytes at a time. Answers with its length and its hash; with
/// echo=1, with each part as soon as it has been read, and with begin=1 flushes something first. For how=none it answers at
/// once, with length characters more, for how=nothing too, with no more than a status, and for how=flushed in two parts, with
/// the given status. For how=abandoned it reads size bytes in all, begins to read more, and answers without waiting for it,
/// or with close=1 closes the connection. With later=1 it does all that after an await. What came of a request with a token a later one is told that names it as outcome,
/// as the client of the first may have gone by then; and one that names it as late what comes of reading on in its body.
/// </summary>
public class UploadHandler : HttpTaskAsyncHandler
{

    static readonly ConcurrentDictionary<string, string> outcomes = new ConcurrentDictionary<string, string>();
    static readonly ConcurrentDictionary<string, Stream> abandoned = new ConcurrentDictionary<string, Stream>();

    public override async Task ProcessRequestAsync(HttpContext context)
    {
        HttpRequest request = context.Request;
        HttpResponse response = context.Response;
        response.ContentType = "text/plain";

        string outcome = "";
        if (request.QueryString["outcome"] != null)
        {
            outcomes.TryGetValue(request.QueryString["outcome"], out outcome);
            response.Write(outcome);
            return;
        }

        if (request.QueryString["late"] != null)
        {
            response.Write(Describe(delegate { return abandoned[request.QueryString["late"]].Read(new byte[10], 0, 10); }));
            return;
        }

        string token = request.QueryString["token"] ?? "";
        outcomes[token] = "started";
        try
        {
            if (request.QueryString["later"] == "1")
                await Task.Delay(1);

            string how = request.QueryString["how"];
            if (how == "none")
            {
                response.Write("answered" + new string('.', int.Parse(request.QueryString["length"] ?? "0")));
                return;
            }

            if (how == "nothing")
            {
                response.StatusCode = 204;
                return;
            }

            if (how == "flushed")
            {
                response.StatusCode = int.Parse(request.QueryString["status"]);
                response.Write("answered");
                response.Flush();
                response.Write(" in parts");
                return;
            }

            if (how == "abandoned")
            {
                Stream rest = request.GetBufferlessInputStream();
                byte[] part = new byte[65536];
                for (int left = int.Parse(request.QueryString["size"]); left > 0;)
                    left -= rest.Read(part, 0, Math.Min(part.Length, left));

                abandoned[token] = rest;
                rest.BeginRead(part, 0, part.Length, delegate(IAsyncResult result) { outcomes[token] = Describe(delegate { return rest.EndRead(result); }); }, null);
                if (request.QueryString["close"] == "1")
                    response.Close();
                else
                    response.Write("answered");

                return;
            }

            if (request.QueryString["begin"] == "1")
            {
                response.Write("begun");
                response.Flush();
            }

            Stream body = Open(request, how);
            byte[] buffer = new byte[int.Parse(request.QueryString["size"] ?? "65536")];
            long length = 0;
            using (SHA1 hash = SHA1.Create())
            {
                while (true)
                {
                    int read = how == "async" ? await body.ReadAsync(buffer, 0, buffer.Length) : body.Read(buffer, 0, buffer.Length);
                    if (read == 0)
                        break;

                    hash.TransformBlock(buffer, 0, read, null, 0);
                    length += read;
                    if (request.QueryString["echo"] == "1")
                    {
                        response.OutputStream.Write(buffer, 0, read);
                        response.Flush();
                    }
                }

                hash.TransformFinalBlock(buffer, 0, 0);
                if (request.QueryString["echo"] != "1")
                    response.Write("length: " + length + "\nhash: " + BitConverter.ToString(hash.Hash) + "\ncontentLength: " + request.ContentLength + "\n");
            }

            outcomes[token] = "read " + length;
        }
        catch (Exception e)
        {
            HttpException http = e as HttpException;
            outcomes[token] = e.GetType().Name + " " + (http == null ? 0 : http.GetHttpCode()) + ": " + e.Message;
            throw;
        }
    }

    static string Describe(Func<int> read)
    {
        try
        {
            return "read " + read();
        }
        catch (Exception e)
        {
            return e.GetType().Name + ": " + e.Message;
        }
    }

    static Stream Open(HttpRequest request, string how)
    {
        switch (how)
        {
            case "file":
                return request.Files[0].InputStream;
            case "buffered":
                return request.GetBufferedInputStream();
            case "bufferless":
            case "async":
                return request.GetBufferlessInputStream();
            case "unlimited":
                return request.GetBufferlessInputStream(true);
            default:
                return request.InputStream;
        }
    }

}
