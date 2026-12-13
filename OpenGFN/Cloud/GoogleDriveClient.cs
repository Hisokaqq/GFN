using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace OpenGFN.Cloud
{
    [DataContract]
    internal sealed class DriveFileItem
    {
        [DataMember(Name = "id")]
        public string Id { get; set; }

        [DataMember(Name = "name")]
        public string Name { get; set; }

        [DataMember(Name = "mimeType")]
        public string MimeType { get; set; }

        [DataMember(Name = "modifiedTime")]
        public string ModifiedTime { get; set; }

        [DataMember(Name = "size")]
        public string Size { get; set; }

        public DateTime GetModifiedTimeUtc()
        {
            if (DateTime.TryParse(
                ModifiedTime,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
                out DateTime parsed))
            {
                return parsed;
            }

            return DateTime.MinValue;
        }
    }

    [DataContract]
    internal sealed class DriveFileListResponse
    {
        [DataMember(Name = "files")]
        public List<DriveFileItem> Files { get; set; }
    }

    [DataContract]
    internal sealed class DriveCreateMetadata
    {
        [DataMember(Name = "name")]
        public string Name { get; set; }

        [DataMember(Name = "mimeType", EmitDefaultValue = false)]
        public string MimeType { get; set; }

        [DataMember(Name = "parents", EmitDefaultValue = false)]
        public List<string> Parents { get; set; }
    }

    /// <summary>
    /// Minimal zero-NuGet Google Drive REST API v3 client using HttpClient and DataContractJsonSerializer.
    /// </summary>
    internal sealed class GoogleDriveClient
    {
        public const string FolderMimeType = "application/vnd.google-apps.folder";
        public const string DefaultApiBaseUrl = "https://www.googleapis.com/drive/v3";
        public const string DefaultUploadBaseUrl = "https://www.googleapis.com/upload/drive/v3";

        private static readonly HttpMethod PatchMethod = new HttpMethod("PATCH");
        private readonly HttpClient _http;
        private readonly string _apiBaseUrl;
        private readonly string _uploadBaseUrl;

        public GoogleDriveClient(
            HttpClient httpClient = null,
            string apiBaseUrl = DefaultApiBaseUrl,
            string uploadBaseUrl = DefaultUploadBaseUrl)
        {
            _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromMinutes(3) };
            _apiBaseUrl = (apiBaseUrl ?? DefaultApiBaseUrl).TrimEnd('/');
            _uploadBaseUrl = (uploadBaseUrl ?? DefaultUploadBaseUrl).TrimEnd('/');
        }

        public async Task<string> EnsureFolderAsync(
            string accessToken,
            string folderName,
            string parentId,
            CancellationToken cancellationToken)
        {
            string escapedName = EscapeDriveQuery(folderName);
            string query = $"name='{escapedName}' and mimeType='{FolderMimeType}' and trashed=false";
            if (!string.IsNullOrEmpty(parentId))
                query += $" and '{EscapeDriveQuery(parentId)}' in parents";

            string url = $"{_apiBaseUrl}/files?q={Uri.EscapeDataString(query)}&fields=files(id,name,mimeType)&pageSize=10";
            using (var req = CreateAuthorizedRequest(HttpMethod.Get, url, accessToken))
            using (HttpResponseMessage resp = await _http.SendAsync(req, cancellationToken))
            {
                string body = await EnsureSuccessBodyAsync(resp, "List folder");
                DriveFileListResponse list = DeserializeJson<DriveFileListResponse>(body);
                DriveFileItem existing = list?.Files?.FirstOrDefault();
                if (existing != null && !string.IsNullOrEmpty(existing.Id))
                    return existing.Id;
            }

            var meta = new DriveCreateMetadata
            {
                Name = folderName,
                MimeType = FolderMimeType,
                Parents = string.IsNullOrEmpty(parentId) ? null : new List<string> { parentId }
            };

            string createJson = SerializeJson(meta);
            using (var req = CreateAuthorizedRequest(HttpMethod.Post, $"{_apiBaseUrl}/files?fields=id,name", accessToken))
            {
                req.Content = new StringContent(createJson, Encoding.UTF8, "application/json");
                using (HttpResponseMessage resp = await _http.SendAsync(req, cancellationToken))
                {
                    string body = await EnsureSuccessBodyAsync(resp, $"Create folder '{folderName}'");
                    DriveFileItem created = DeserializeJson<DriveFileItem>(body);
                    if (created == null || string.IsNullOrEmpty(created.Id))
                        throw new InvalidOperationException($"Google Drive did not return folder ID for '{folderName}'.");
                    return created.Id;
                }
            }
        }

        public async Task<List<DriveFileItem>> ListFilesInFolderAsync(
            string accessToken,
            string folderId,
            bool foldersOnly,
            CancellationToken cancellationToken)
        {
            string query = $"'{EscapeDriveQuery(folderId)}' in parents and trashed=false";
            query += foldersOnly
                ? $" and mimeType='{FolderMimeType}'"
                : $" and mimeType!='{FolderMimeType}'";

            string url =
                $"{_apiBaseUrl}/files?q={Uri.EscapeDataString(query)}" +
                "&fields=files(id,name,mimeType,modifiedTime,size)&orderBy=modifiedTime%20desc&pageSize=100";

            using (var req = CreateAuthorizedRequest(HttpMethod.Get, url, accessToken))
            using (HttpResponseMessage resp = await _http.SendAsync(req, cancellationToken))
            {
                string body = await EnsureSuccessBodyAsync(resp, "List Drive files");
                DriveFileListResponse list = DeserializeJson<DriveFileListResponse>(body);
                return list?.Files ?? new List<DriveFileItem>();
            }
        }

        public async Task<DriveFileItem> UploadOrUpdateZipAsync(
            string accessToken,
            string parentFolderId,
            string fileName,
            byte[] zipBytes,
            string existingFileId,
            CancellationToken cancellationToken)
        {
            bool isUpdate = !string.IsNullOrWhiteSpace(existingFileId);
            var metadata = new DriveCreateMetadata
            {
                Name = fileName,
                Parents = isUpdate ? null : new List<string> { parentFolderId }
            };

            string metadataJson = SerializeJson(metadata);
            string boundary = "gfn_unchained_" + Guid.NewGuid().ToString("N");
            byte[] payload = BuildMultipartRelatedBody(boundary, metadataJson, "application/zip", zipBytes);

            string url = isUpdate
                ? $"{_uploadBaseUrl}/files/{Uri.EscapeDataString(existingFileId)}?uploadType=multipart&fields=id,name,modifiedTime,size"
                : $"{_uploadBaseUrl}/files?uploadType=multipart&fields=id,name,modifiedTime,size";

            HttpMethod method = isUpdate ? PatchMethod : HttpMethod.Post;
            using (var req = CreateAuthorizedRequest(method, url, accessToken))
            {
                var content = new ByteArrayContent(payload);
                content.Headers.ContentType = MediaTypeHeaderValue.Parse($"multipart/related; boundary={boundary}");
                req.Content = content;

                using (HttpResponseMessage resp = await _http.SendAsync(req, cancellationToken))
                {
                    string body = await EnsureSuccessBodyAsync(resp, $"Upload '{fileName}'");
                    return DeserializeJson<DriveFileItem>(body) ?? new DriveFileItem { Name = fileName };
                }
            }
        }

        public async Task<byte[]> DownloadFileAsync(
            string accessToken,
            string fileId,
            CancellationToken cancellationToken)
        {
            string url = $"{_apiBaseUrl}/files/{Uri.EscapeDataString(fileId)}?alt=media";
            using (var req = CreateAuthorizedRequest(HttpMethod.Get, url, accessToken))
            using (HttpResponseMessage resp = await _http.SendAsync(req, cancellationToken))
            {
                if (!resp.IsSuccessStatusCode)
                {
                    string err = await resp.Content.ReadAsStringAsync();
                    throw new InvalidOperationException($"Drive download failed ({(int)resp.StatusCode}): {err}");
                }

                return await resp.Content.ReadAsByteArrayAsync();
            }
        }

        public async Task DeleteFileAsync(
            string accessToken,
            string fileId,
            CancellationToken cancellationToken)
        {
            string url = $"{_apiBaseUrl}/files/{Uri.EscapeDataString(fileId)}";
            using (var req = CreateAuthorizedRequest(HttpMethod.Delete, url, accessToken))
            using (HttpResponseMessage resp = await _http.SendAsync(req, cancellationToken))
            {
                if (!resp.IsSuccessStatusCode && (int)resp.StatusCode != 404)
                {
                    string err = await resp.Content.ReadAsStringAsync();
                    throw new InvalidOperationException($"Drive delete failed ({(int)resp.StatusCode}): {err}");
                }
            }
        }

        public static byte[] BuildMultipartRelatedBody(
            string boundary,
            string metadataJson,
            string mediaMimeType,
            byte[] mediaBytes)
        {
            using (var ms = new MemoryStream())
            {
                void WriteAscii(string s)
                {
                    byte[] b = Encoding.UTF8.GetBytes(s);
                    ms.Write(b, 0, b.Length);
                }

                WriteAscii($"--{boundary}\r\n");
                WriteAscii("Content-Type: application/json; charset=UTF-8\r\n\r\n");
                WriteAscii(metadataJson);
                WriteAscii($"\r\n--{boundary}\r\n");
                WriteAscii($"Content-Type: {mediaMimeType}\r\n\r\n");
                if (mediaBytes != null && mediaBytes.Length > 0)
                    ms.Write(mediaBytes, 0, mediaBytes.Length);
                WriteAscii($"\r\n--{boundary}--\r\n");
                return ms.ToArray();
            }
        }

        private static HttpRequestMessage CreateAuthorizedRequest(HttpMethod method, string url, string accessToken)
        {
            var req = new HttpRequestMessage(method, url);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            return req;
        }

        private static async Task<string> EnsureSuccessBodyAsync(HttpResponseMessage resp, string operation)
        {
            string body = await resp.Content.ReadAsStringAsync();
            if (!resp.IsSuccessStatusCode)
                throw new InvalidOperationException($"{operation} failed ({(int)resp.StatusCode}): {body}");
            return body;
        }

        private static string EscapeDriveQuery(string value) =>
            (value ?? string.Empty).Replace("\\", "\\\\").Replace("'", "\\'");

        private static string SerializeJson<T>(T obj)
        {
            using (var ms = new MemoryStream())
            {
                var serializer = new DataContractJsonSerializer(typeof(T));
                serializer.WriteObject(ms, obj);
                return Encoding.UTF8.GetString(ms.ToArray());
            }
        }

        private static T DeserializeJson<T>(string json) where T : class
        {
            if (string.IsNullOrWhiteSpace(json))
                return null;

            using (var ms = new MemoryStream(Encoding.UTF8.GetBytes(json)))
            {
                var serializer = new DataContractJsonSerializer(typeof(T));
                return serializer.ReadObject(ms) as T;
            }
        }
    }
}
