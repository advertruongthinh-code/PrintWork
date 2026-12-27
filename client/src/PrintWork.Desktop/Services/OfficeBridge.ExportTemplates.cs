using System;
using System.Collections.Generic;
using System.Net;
using System.Text.Json;
using System.Threading.Tasks;
using PrintWork.Core.Services;

namespace PrintWork.Desktop.Services
{
    /// <summary>Saved export templates of the signed-in account (#223). The server keeps and checks them; nothing is stored on this PC.</summary>
    internal sealed partial class OfficeBridge
    {
        private void AddTemplateRoutes()
        {
            _routes["GET export-templates"] = c => TemplatesAsync(_api.GetExportTemplatesAsync(c.Ct));
            _routes["PUT export-templates/{key}"] = c =>
            {
                // As raw values: fields of a newer page reach the server too.
                Dictionary<string, JsonElement> template = Read<Dictionary<string, JsonElement>>(c.Request);
                RequireCurrent(c);
                return TemplatesAsync(_api.PutExportTemplateAsync(TemplateId(c), template, c.Ct));
            };
            _routes["DELETE export-templates/{key}"] = c =>
            {
                RequireCurrent(c);
                return TemplatesAsync(_api.DeleteExportTemplateAsync(TemplateId(c), c.Ct));
            };
        }

        private static Guid TemplateId(Call c) => Guid.Parse(c.Request.Path.Split('/')[4]);

        /// <summary>supported is false on a server without these routes, the only one that answers 404; it also ignores the columns of a closed month.</summary>
        private static async Task<LocalResponse> TemplatesAsync(Task<JsonElement> call)
        {
            try
            {
                return LocalResponse.Json(200, new { supported = true, templates = (await call.ConfigureAwait(false)).GetProperty("templates") });
            }
            catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return LocalResponse.Json(200, new { supported = false, templates = Array.Empty<object>() });
            }
        }
    }
}
