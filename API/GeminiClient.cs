using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace RevitAiAssistant.API
{
    public class GeminiFunctionCall
    {
        public string Name { get; set; }
        public JObject Arguments { get; set; }
    }

    public class GeminiResponse
    {
        public string Text { get; set; }
        public GeminiFunctionCall FunctionCall { get; set; }
        public bool IsError { get; set; }
    }

    public class GeminiClient
    {
        private readonly string _apiKey;
        private readonly string _modelName;
        private static readonly HttpClient _httpClient = new HttpClient();
        private const int MaxHistoryEntries = 40;
        
        // Store conversation history
        private readonly List<object> _history = new List<object>();
        private string _systemInstruction;

        // Define our universal tools
        private readonly object[] _tools = new object[]
        {
            new
            {
                functionDeclarations = new object[]
                {
                    new
                    {
                        name = "RevitQueryElements",
                        description = "Queries the Revit document for elements based on category. Use this to count elements or find specific types of objects. Counts are element counts and should be presented with the unit ชิ้น.",
                        parameters = new
                        {
                            type = "OBJECT",
                            properties = new
                            {
                                category = new { type = "STRING", description = "The Revit category name, e.g. 'Doors', 'Windows', 'Walls'. Use 'All' if not specific." },
                                scope = new { type = "STRING", description = "Scope of search: 'ActiveView' or 'Project'. Default is 'Project'." },
                                element_type = new { type = "STRING", description = "Type of element to query: 'Instances' (placed objects) or 'Types' (loaded families/symbols). Default is 'Instances'." }
                            },
                            required = new[] { "category" }
                        }
                    },
                    new
                    {
                        name = "RevitGetElementData",
                        description = "Retrieves detailed parameters and properties of specific Revit elements. Useful for reading values like Width, Height, Fire Rating, Material, or specific properties. Parameter values use Revit display/project units when available; preserve units exactly when presenting them.",
                        parameters = new
                        {
                            type = "OBJECT",
                            properties = new
                            {
                                element_ids = new { type = "ARRAY", items = new { type = "STRING" }, description = "List of Revit Element IDs to query. Leave empty to use current user selection." },
                                parameter_names = new { type = "ARRAY", items = new { type = "STRING" }, description = "List of specific parameter names to fetch. If empty, all non-empty parameters are returned." }
                            }
                        }
                    },
                    new
                    {
                        name = "RevitQuantityTakeoff",
                        description = "Creates a read-only quantity takeoff table from Revit elements. Use this for BOQ, quantity takeoff, schedules, counts by type/family/level, or summaries such as doors by type and walls by area. Quantity columns are returned with explicit Thailand-friendly metric units.",
                        parameters = new
                        {
                            type = "OBJECT",
                            properties = new
                            {
                                category = new { type = "STRING", description = "The Revit category name, e.g. 'Doors', 'Windows', 'Walls', 'Floors'. Ask the user if the category is unclear." },
                                scope = new { type = "STRING", description = "Scope of takeoff: 'Project' or 'ActiveView'. Default is 'Project'." },
                                group_by = new { type = "ARRAY", items = new { type = "STRING" }, description = "Columns to group by. Supported values: 'ElementId', 'ElementName', 'Category', 'Family', 'Type', 'Level', or exact parameter names. Use ['ElementId','Type'] when the user asks to separate each individual element. Default is ['Family','Type']." },
                                include_parameters = new { type = "ARRAY", items = new { type = "STRING" }, description = "Optional parameter columns to include in the table. If grouped rows contain multiple values, the host returns '(varies)'." },
                                quantity_mode = new { type = "STRING", description = "Quantity calculation mode: 'Count', 'Length', 'Area', or 'Volume'. Default is 'Count'. Returned units are Count=ชิ้น, Length=ม., Area=ตร.ม., Volume=ลบ.ม." },
                                max_rows = new { type = "INTEGER", description = "Maximum rows to return. Default is 50, maximum is 200." }
                            },
                            required = new[] { "category" }
                        }
                    },
                    new
                    {
                        name = "RevitUpdateElement",
                        description = "Requests an update to instance parameters of Revit elements. The host application will show a confirmation dialog before any model change is committed. Do not use this for type parameters unless the user explicitly asks for a type-wide change.",
                        parameters = new
                        {
                            type = "OBJECT",
                            properties = new
                            {
                                updates = new
                                {
                                    type = "ARRAY",
                                    description = "List of updates to perform.",
                                    items = new
                                    {
                                        type = "OBJECT",
                                        properties = new
                                        {
                                            element_id = new { type = "STRING", description = "The Revit Element ID." },
                                            parameter_name = new { type = "STRING", description = "The exact name of the parameter to update." },
                                            new_value = new { type = "STRING", description = "The new value to set. Must be provided as a string." }
                                        },
                                        required = new[] { "element_id", "parameter_name", "new_value" }
                                    }
                                }
                            },
                            required = new[] { "updates" }
                        }
                    }
                }
            }
        };

        public GeminiClient(string apiKey, string modelName = "gemini-3.5-flash")
        {
            _apiKey = apiKey;
            _modelName = modelName;
        }

        public void ClearHistory()
        {
            _history.Clear();
        }

        public async Task<GeminiResponse> SendMessageAsync(string prompt, string systemInstruction = null, CancellationToken cancellationToken = default(CancellationToken))
        {
            if (string.IsNullOrEmpty(_apiKey))
                return new GeminiResponse { IsError = true, Text = "Error: API Key is missing." };

            _systemInstruction = systemInstruction;

            // Add user message to history
            _history.Add(new
            {
                role = "user",
                parts = new[] { new { text = prompt } }
            });

            PruneHistory();
            return await ExecuteRequestAsync(cancellationToken);
        }

        public async Task<GeminiResponse> SendFunctionResponseAsync(string functionName, object responseObj, CancellationToken cancellationToken = default(CancellationToken))
        {
            // Add function response to history
            _history.Add(new
            {
                role = "function",
                parts = new[]
                {
                    new
                    {
                        functionResponse = new
                        {
                            name = functionName,
                            response = new
                            {
                                name = functionName,
                                content = responseObj
                            }
                        }
                    }
                }
            });

            PruneHistory();
            return await ExecuteRequestAsync(cancellationToken);
        }

        private async Task<GeminiResponse> ExecuteRequestAsync(CancellationToken cancellationToken)
        {
            string url = $"https://generativelanguage.googleapis.com/v1beta/models/{_modelName}:generateContent?key={_apiKey}";

            var requestBody = new
            {
                systemInstruction = string.IsNullOrEmpty(_systemInstruction) ? null : new
                {
                    parts = new[] { new { text = _systemInstruction } }
                },
                contents = _history,
                tools = _tools
            };

            string jsonBody = JsonConvert.SerializeObject(requestBody);

            int maxRetries = 3;
            int baseDelayMs = 2000;

            for (int attempt = 1; attempt <= maxRetries; attempt++)
            {
                try
                {
                    var content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
                    HttpResponseMessage response = await _httpClient.PostAsync(url, content, cancellationToken);
                    string responseJson = await response.Content.ReadAsStringAsync();

                    if (!response.IsSuccessStatusCode)
                    {
                        if ((int)response.StatusCode == 429)
                        {
                            return new GeminiResponse { IsError = true, Text = $"API Error: 429 - Rate Limit Exceeded.\nคุณใช้คำถามรัวเกินไปสำหรับ API แบบฟรี โปรดรอ 1 นาทีแล้วลองใหม่ครับ" };
                        }
                        
                        if ((int)response.StatusCode == 503)
                        {
                            if (attempt == maxRetries)
                                return new GeminiResponse { IsError = true, Text = $"API Error: 503 - Servers are too busy.\n{responseJson}" };
                            
                            await Task.Delay(baseDelayMs * attempt, cancellationToken);
                            continue;
                        }
                        return new GeminiResponse { IsError = true, Text = $"API Error: {response.StatusCode}\n{responseJson}" };
                    }

                    JObject result = JObject.Parse(responseJson);
                    var candidate = result.SelectToken("candidates[0]");
                    if (candidate == null)
                        return new GeminiResponse { IsError = true, Text = "Error: Invalid response format from Gemini." };

                    var parts = candidate.SelectToken("content.parts") as JArray;
                    if (parts != null && parts.Count > 0)
                    {
                        // Add model response to history
                        _history.Add(new
                        {
                            role = "model",
                            parts = parts
                        });

                        var firstPart = parts[0];
                        
                        // Check for function call
                        var functionCallToken = firstPart.SelectToken("functionCall");
                        if (functionCallToken != null)
                        {
                            return new GeminiResponse
                            {
                                FunctionCall = new GeminiFunctionCall
                                {
                                    Name = functionCallToken["name"]?.ToString(),
                                    Arguments = functionCallToken["args"] as JObject
                                }
                            };
                        }

                        // Check for text
                        var textToken = firstPart.SelectToken("text");
                        if (textToken != null)
                        {
                            return new GeminiResponse { Text = textToken.ToString() };
                        }
                    }

                    return new GeminiResponse { IsError = true, Text = "Error: Empty response parts." };
                }
                catch (TaskCanceledException)
                {
                    if (cancellationToken.IsCancellationRequested)
                        return new GeminiResponse { IsError = true, Text = "Request cancelled." };

                    if (attempt == maxRetries) return new GeminiResponse { IsError = true, Text = "Error: Connection timed out." };
                    await Task.Delay(baseDelayMs * attempt, cancellationToken);
                }
                catch (Exception ex)
                {
                    return new GeminiResponse { IsError = true, Text = $"Exception: {ex.Message}" };
                }
            }

            return new GeminiResponse { IsError = true, Text = "Error: Request failed after retries." };
        }

        private void PruneHistory()
        {
            if (_history.Count <= MaxHistoryEntries)
                return;

            int removeCount = _history.Count - MaxHistoryEntries;
            _history.RemoveRange(0, removeCount);

            while (_history.Count > 0 && IsFunctionCallTurn(_history[0]))
            {
                _history.RemoveAt(0);
            }
        }

        private bool IsFunctionCallTurn(object historyEntry)
        {
            try
            {
                JObject entry = JObject.FromObject(historyEntry);
                string role = entry["role"]?.ToString();
                if (!string.Equals(role, "model", StringComparison.OrdinalIgnoreCase))
                    return false;

                JArray parts = entry["parts"] as JArray;
                return parts != null && parts.Any(part => part["functionCall"] != null);
            }
            catch
            {
                return false;
            }
        }
    }
}
