using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PrintWork.Deployer.Core.Contracts
{
    /// <summary>Strict reading of one flat JSON object: duplicate keys and wrong value kinds are errors.</summary>
    internal sealed class JsonFields
    {
        private readonly Dictionary<string, JsonElement> _fields;
        private readonly DeployerErrorCode _code;
        private readonly string _what;

        private JsonFields(Dictionary<string, JsonElement> fields, DeployerErrorCode code, string what)
        {
            _fields = fields;
            _code = code;
            _what = what;
        }

        public static JsonFields Read(string? json, DeployerErrorCode code, string what)
        {
            if (json is null)
            {
                throw new DeployerException(code, what + " is empty");
            }

            try
            {
                using JsonDocument doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                {
                    throw new DeployerException(code, what + " must be a JSON object");
                }

                var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                foreach (JsonProperty p in doc.RootElement.EnumerateObject())
                {
                    if (fields.ContainsKey(p.Name))
                    {
                        throw new DeployerException(code, what + " has a duplicate field: " + p.Name);
                    }

                    fields.Add(p.Name, p.Value.Clone());
                }

                return new JsonFields(fields, code, what);
            }
            catch (JsonException ex)
            {
                throw new DeployerException(code, what + " is not valid JSON: " + ex.Message);
            }
        }

        public string String(string name)
        {
            JsonElement e = Require(name);
            if (e.ValueKind != JsonValueKind.String)
            {
                throw Fail(name, "must be a string");
            }

            return e.GetString() ?? string.Empty;
        }

        public long Integer(string name)
        {
            JsonElement e = Require(name);
            string raw = e.GetRawText();
            if (e.ValueKind != JsonValueKind.Number || !Regex.IsMatch(raw, @"\A(0|[1-9][0-9]{0,17})\z"))
            {
                throw Fail(name, "must be a plain non-negative integer");
            }

            return long.Parse(raw, CultureInfo.InvariantCulture);
        }

        private JsonElement Require(string name)
        {
            if (!_fields.TryGetValue(name, out JsonElement e))
            {
                throw Fail(name, "is missing");
            }

            return e;
        }

        private DeployerException Fail(string name, string problem) =>
            new DeployerException(_code, _what + " field " + name + " " + problem);
    }
}
