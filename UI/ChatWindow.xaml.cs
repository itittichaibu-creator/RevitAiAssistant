using System;
using System.Linq;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using Newtonsoft.Json.Linq;
using Autodesk.Revit.UI;
using Autodesk.Revit.DB;
using RevitAiAssistant.API;

namespace RevitAiAssistant.UI
{
    public partial class ChatWindow : Window
    {
        private UIApplication _uiApp;
        private GeminiClient _geminiClient;
        private bool _cancelRequested = false;
        private CancellationTokenSource _cancellationTokenSource;
        private const int MaxToolCallsPerUserMessage = 5;
        private const int DefaultTakeoffMaxRows = 50;
        private const int HardTakeoffMaxRows = 200;
        private static readonly string ApiKeyStorePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "MTC",
            "RevitAiAssistant",
            "gemini_api_key.dat");

        private class TakeoffAccumulator
        {
            public Dictionary<string, string> GroupValues { get; set; }
            public Dictionary<string, HashSet<string>> ParameterValues { get; set; }
            public int Count { get; set; }
            public double Quantity { get; set; }
            public string SampleElementId { get; set; }
        }

        public ChatWindow(UIApplication uiApp)
        {
            InitializeComponent();
            _uiApp = uiApp;
            LoadSavedApiKey();
        }

        private async void btnSend_Click(object sender, RoutedEventArgs e)
        {
            await SendMessage();
        }

        private async void txtInput_KeyUp(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None)
            {
                e.Handled = true;
                await SendMessage();
            }
        }

        private async Task SendMessage()
        {
            string prompt = txtInput.Text.Trim();
            if (string.IsNullOrEmpty(prompt)) return;

            string apiKey = pwdApiKey.Password;
            if (string.IsNullOrEmpty(apiKey))
            {
                MessageBox.Show("Please enter your Gemini API Key first.", "API Key Required", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            SaveApiKey(apiKey);

            string selectedModel = "gemini-3.5-flash";
            if (cmbModel.SelectedItem is System.Windows.Controls.ComboBoxItem selectedItem)
            {
                selectedModel = selectedItem.Content.ToString();
            }

            // Reset cancellation flag
            _cancelRequested = false;
            _cancellationTokenSource?.Dispose();
            _cancellationTokenSource = new CancellationTokenSource();
            btnStop.IsEnabled = true;

            // Update UI: User message
            AppendToHistory("You", prompt);
            txtInput.Clear();
            
            txtStatus.Text = "Gemini is thinking...";
            btnSend.IsEnabled = false;

            try
            {
                if (_geminiClient == null)
                {
                    _geminiClient = new GeminiClient(apiKey, selectedModel);
                }

                string systemInstruction = GetRevitContext();
                GeminiResponse response = await _geminiClient.SendMessageAsync(prompt, systemInstruction, _cancellationTokenSource.Token);
                
                await HandleGeminiResponse(response, 0);
            }
            catch (OperationCanceledException)
            {
                AppendToHistory("System", "Execution stopped by user.");
            }
            catch (Exception ex)
            {
                AppendToHistory("System", $"Error: {ex.Message}");
            }
            finally
            {
                txtStatus.Text = "Ready";
                btnSend.IsEnabled = true;
                btnStop.IsEnabled = false;
                scrollViewer.ScrollToEnd();
                txtInput.Focus();
            }
        }

        private async Task HandleGeminiResponse(GeminiResponse response, int toolDepth)
        {
            if (response.IsError)
            {
                AppendToHistory("System", response.Text);
                return;
            }

            if (response.FunctionCall != null)
            {
                if (_cancelRequested || _cancellationTokenSource?.IsCancellationRequested == true)
                {
                    AppendToHistory("System", "Execution stopped by user.");
                    return;
                }

                if (toolDepth >= MaxToolCallsPerUserMessage)
                {
                    AppendToHistory("System", "Stopped: AI requested too many tool calls in one message. Please review the current result before continuing.");
                    return;
                }

                // UI feedback
                AppendToHistory("System", $"Executing tool: {response.FunctionCall.Name}...");

                if (response.FunctionCall.Name == "RevitUpdateElement" && !ConfirmUpdateRequest(response.FunctionCall))
                {
                    AppendToHistory("System", "Model update cancelled before making changes.");
                    return;
                }
                
                object functionResult = null;
                // Execute Revit API safely on Main Thread
                await RevitEvent.RunAsync(app =>
                {
                    functionResult = ExecuteRevitTool(app, response.FunctionCall);
                });

                // Add a 10-second breathing room to prevent triggering Google's Free Tier burst rate limit
                await Task.Delay(3000, _cancellationTokenSource.Token);

                // Send result back to Gemini
                if (_cancelRequested) 
                {
                    AppendToHistory("System", "Execution stopped by user.");
                    return;
                }
                
                GeminiResponse followUpResponse = await _geminiClient.SendFunctionResponseAsync(response.FunctionCall.Name, functionResult, _cancellationTokenSource.Token);
                
                if (_cancelRequested) 
                {
                    AppendToHistory("System", "Execution stopped by user.");
                    return;
                }

                // Process recursively in case it calls another tool
                await HandleGeminiResponse(followUpResponse, toolDepth + 1);
            }
            else if (!string.IsNullOrEmpty(response.Text))
            {
                AppendToHistory("Gemini", response.Text);
            }
        }

        private object ExecuteRevitTool(UIApplication app, GeminiFunctionCall functionCall)
        {
            try
            {
                if (functionCall.Name == "RevitQueryElements")
                {
                    string categoryString = functionCall.Arguments["category"]?.ToString() ?? "All";
                    string scopeString = functionCall.Arguments["scope"]?.ToString() ?? "Project";
                    string typeString = functionCall.Arguments["element_type"]?.ToString() ?? "Instances";
                    
                    Document doc = app.ActiveUIDocument.Document;
                    FilteredElementCollector collector;
                    
                    if (scopeString.Equals("ActiveView", StringComparison.OrdinalIgnoreCase))
                        collector = new FilteredElementCollector(doc, doc.ActiveView.Id);
                    else
                        collector = new FilteredElementCollector(doc); // Project scope

                    if (typeString.Equals("Types", StringComparison.OrdinalIgnoreCase))
                        collector.WhereElementIsElementType();
                    else
                        collector.WhereElementIsNotElementType();

                    var summary = new Dictionary<string, dynamic>();
                    int totalFound = 0;

                    foreach (Element elem in collector)
                    {
                        if (elem.Category == null) continue;
                        
                        string catName = elem.Category.Name;
                        if (categoryString != "All" && !catName.Equals(categoryString, StringComparison.OrdinalIgnoreCase))
                            continue;

                        // Extract Family and Type names
                        string familyName = "System/Unknown";
                        string typeName = elem.Name;

                        if (elem is FamilyInstance fi && fi.Symbol != null)
                        {
                            familyName = fi.Symbol.FamilyName;
                        }
                        else if (elem is HostObject) // Walls, Floors, Roofs
                        {
                            familyName = catName;
                        }
                        else if (elem is ElementType elementType) // Handle Types
                        {
                            familyName = elementType.FamilyName;
                        }

                        string key = $"Category: {catName} | Family: {familyName} | Type: {typeName}";
                        
#if REVIT2024_OR_GREATER
                        long elemId = elem.Id.Value;
#else
                        long elemId = elem.Id.IntegerValue;
#endif

                        if (summary.ContainsKey(key))
                        {
                            summary[key] = new { Count = summary[key].Count + 1, SampleId = summary[key].SampleId };
                        }
                        else
                        {
                            summary[key] = new { Count = 1, SampleId = elemId };
                        }
                        
                        totalFound++;
                    }

                    // Get top 50 items to avoid token limits
                    var topItems = summary.Select(kvp => new { Element = kvp.Key, Count = kvp.Value.Count, SampleId = kvp.Value.SampleId })
                                          .OrderByDescending(x => (int)x.Count)
                                          .Take(50)
                                          .ToList();

                    return new 
                    { 
                        status = "success", 
                        message = $"Queried {scopeString} for {typeString}.",
                        count_unit = "ชิ้น",
                        unit_note = "Element counts are reported in ชิ้น.",
                        total_matched = totalFound,
                        data = topItems 
                    };
                }
                else if (functionCall.Name == "RevitGetElementData")
                {
                    Document doc = app.ActiveUIDocument.Document;
                    List<ElementId> idsToQuery = new List<ElementId>();

                    // 1. Parse requested IDs
                    var elementIdsArg = functionCall.Arguments["element_ids"] as JArray;
                    if (elementIdsArg != null && elementIdsArg.Count > 0)
                    {
                        foreach (var token in elementIdsArg)
                        {
                            if (long.TryParse(token.ToString(), out long idLong))
                            {
                                idsToQuery.Add(new ElementId(idLong));
                            }
                        }
                    }
                    else
                    {
                        // Fallback to active selection if no IDs provided
                        idsToQuery = app.ActiveUIDocument.Selection.GetElementIds().ToList();
                    }

                    if (idsToQuery.Count == 0)
                    {
                        return new { status = "error", message = "No element IDs provided and nothing is selected in Revit. Please ask the user to select an element." };
                    }

                    // 2. Parse requested parameter names
                    List<string> requestedParams = new List<string>();
                    var paramNamesArg = functionCall.Arguments["parameter_names"] as JArray;
                    if (paramNamesArg != null && paramNamesArg.Count > 0)
                    {
                        requestedParams = paramNamesArg.Select(t => t.ToString().ToLower()).ToList();
                    }

                    // 3. Extract parameter data
                    var results = new List<object>();
                    int count = 0;
                    
                    foreach (var id in idsToQuery)
                    {
                        if (count >= 10) break; // Hard limit to prevent Token Overflow

                        Element elem = doc.GetElement(id);
                        if (elem == null) continue;

                        var paramDict = new Dictionary<string, string>();
                        
                        // Extract Instance Parameters
                        foreach (Parameter p in elem.Parameters)
                        {
                            if (!p.HasValue) continue;
                            string pName = p.Definition.Name;
                            if (requestedParams.Count > 0 && !requestedParams.Contains(pName.ToLower())) continue;

                            string pValue = GetParameterDisplayValue(p);
                            if (!string.IsNullOrEmpty(pValue)) paramDict[pName] = pValue;
                        }

                        // Extract Type Parameters
                        if (elem is FamilyInstance fi && fi.Symbol != null)
                        {
                            foreach (Parameter p in fi.Symbol.Parameters)
                            {
                                if (!p.HasValue) continue;
                                string pName = p.Definition.Name;
                                if (requestedParams.Count > 0 && !requestedParams.Contains(pName.ToLower())) continue;

                                string pValue = GetParameterDisplayValue(p);
                                if (!string.IsNullOrEmpty(pValue) && !paramDict.ContainsKey(pName))
                                {
                                    paramDict[$"[Type] {pName}"] = pValue;
                                }
                            }
                        }
                        else if (elem is HostObject hostElem)
                        {
                            ElementType hostType = doc.GetElement(hostElem.GetTypeId()) as ElementType;
                            if (hostType != null)
                            {
                                foreach (Parameter p in hostType.Parameters)
                                {
                                    if (!p.HasValue) continue;
                                    string pName = p.Definition.Name;
                                    if (requestedParams.Count > 0 && !requestedParams.Contains(pName.ToLower())) continue;

                                    string pValue = GetParameterDisplayValue(p);
                                    if (!string.IsNullOrEmpty(pValue) && !paramDict.ContainsKey(pName))
                                    {
                                        paramDict[$"[Type] {pName}"] = pValue;
                                    }
                                }
                            }
                        }

                        results.Add(new
                        {
                            id = elem.Id.Value.ToString(),
                            category = elem.Category?.Name ?? "Unknown",
                            name = elem.Name,
                            parameters = paramDict
                        });

                        count++;
                    }

                    return new
                    {
                        status = "success",
                        message = $"Retrieved data for {results.Count} elements (limited to 10).",
                        unit_note = "Parameter values use Revit display/project units when available. If a parameter has no display unit, the raw stored value is returned.",
                        total_requested = idsToQuery.Count,
                        data = results
                    };
                }
                else if (functionCall.Name == "RevitQuantityTakeoff")
                {
                    return ExecuteQuantityTakeoff(app, functionCall);
                }
                else if (functionCall.Name == "RevitUpdateElement")
                {
                    Document doc = app.ActiveUIDocument.Document;
                    var updatesArg = functionCall.Arguments["updates"] as JArray;
                    
                    if (updatesArg == null || updatesArg.Count == 0)
                    {
                        return new { status = "error", message = "No updates provided." };
                    }

                    var results = new List<object>();
                    int successCount = 0;

                    using (Transaction tx = new Transaction(doc, "AI Parameter Update"))
                    {
                        tx.Start();

                        foreach (var token in updatesArg)
                        {
                            var update = token as JObject;
                            if (update == null) continue;

                            string idStr = update["element_id"]?.ToString();
                            string paramName = update["parameter_name"]?.ToString();
                            string newValue = update["new_value"]?.ToString();

                            if (string.IsNullOrEmpty(idStr) || string.IsNullOrEmpty(paramName))
                            {
                                results.Add(new { status = "error", message = "Missing element_id or parameter_name." });
                                continue;
                            }

                            if (long.TryParse(idStr, out long idLong))
                            {
                                ElementId elemId = new ElementId(idLong);
                                Element elem = doc.GetElement(elemId);

                                if (elem == null)
                                {
                                    results.Add(new { element_id = idStr, status = "error", message = "Element not found." });
                                    continue;
                                }

                                Parameter p = elem.LookupParameter(paramName);

                                if (p == null)
                                {
                                    results.Add(new { element_id = idStr, parameter_name = paramName, status = "error", message = "Instance parameter not found. Type parameter updates are blocked in this PoC to avoid changing every element of the same type." });
                                    continue;
                                }

                                if (p.IsReadOnly)
                                {
                                    results.Add(new { element_id = idStr, parameter_name = paramName, status = "error", message = "Parameter is Read-Only and cannot be modified." });
                                    continue;
                                }

                                try
                                {
                                    bool success = false;
                                    switch (p.StorageType)
                                    {
                                        case StorageType.String:
                                            success = p.Set(newValue);
                                            break;
                                        case StorageType.Integer:
                                            if (int.TryParse(newValue, out int intVal)) success = p.Set(intVal);
                                            break;
                                        case StorageType.Double:
                                            success = TrySetDoubleParameter(p, newValue);
                                            break;
                                        case StorageType.ElementId:
                                            if (long.TryParse(newValue, out long idVal)) success = p.Set(new ElementId(idVal));
                                            break;
                                    }

                                    if (success)
                                    {
                                        successCount++;
                                        results.Add(new { element_id = idStr, parameter_name = paramName, status = "success", new_value = newValue });
                                    }
                                    else
                                    {
                                        results.Add(new { element_id = idStr, parameter_name = paramName, status = "error", message = "Failed to set parameter due to format/type mismatch." });
                                    }
                                }
                                catch (Exception ex)
                                {
                                    results.Add(new { element_id = idStr, parameter_name = paramName, status = "error", message = ex.Message });
                                }
                            }
                            else
                            {
                                results.Add(new { element_id = idStr, status = "error", message = "Invalid element_id format." });
                            }
                        }

                        if (successCount > 0)
                            tx.Commit();
                        else
                            tx.RollBack();
                    }

                    return new
                    {
                        status = successCount > 0 ? "success" : "error",
                        message = $"Processed {updatesArg.Count} updates. Successful updates: {successCount}.",
                        data = results
                    };
                }
                
                return new { status = "error", message = $"Function {functionCall.Name} is not implemented." };
            }
            catch (Exception ex)
            {
                return new { status = "error", message = ex.Message };
            }
        }

        private object ExecuteQuantityTakeoff(UIApplication app, GeminiFunctionCall functionCall)
        {
            Document doc = app.ActiveUIDocument.Document;
            string categoryString = functionCall.Arguments["category"]?.ToString();
            string scopeString = functionCall.Arguments["scope"]?.ToString() ?? "Project";
            string requestedQuantityMode = functionCall.Arguments["quantity_mode"]?.ToString() ?? "Count";
            string quantityMode = NormalizeQuantityMode(requestedQuantityMode);
            int maxRows = ParseMaxRows(functionCall.Arguments["max_rows"]);
            string quantityUnit = GetQuantityUnitLabel(quantityMode);
            string countColumnName = "Count (ชิ้น)";
            string quantityColumnName = GetQuantityColumnName(quantityMode);

            if (string.IsNullOrWhiteSpace(categoryString))
                return new { status = "error", message = "Category is required for quantity takeoff." };

            List<string> groupBy = GetStringArray(functionCall.Arguments["group_by"]);
            if (groupBy.Count == 0)
            {
                groupBy.Add("Family");
                groupBy.Add("Type");
            }

            List<string> includeParameters = GetStringArray(functionCall.Arguments["include_parameters"]);

            FilteredElementCollector collector = scopeString.Equals("ActiveView", StringComparison.OrdinalIgnoreCase)
                ? new FilteredElementCollector(doc, doc.ActiveView.Id)
                : new FilteredElementCollector(doc);

            collector.WhereElementIsNotElementType();

            var groups = new Dictionary<string, TakeoffAccumulator>();
            int totalMatched = 0;
            int quantityReadFailures = 0;

            foreach (Element elem in collector)
            {
                if (elem.Category == null)
                    continue;

                string catName = elem.Category.Name;
                if (!catName.Equals(categoryString, StringComparison.OrdinalIgnoreCase))
                    continue;

                totalMatched++;

                var groupValues = new Dictionary<string, string>();
                foreach (string groupColumn in groupBy)
                {
                    groupValues[groupColumn] = GetTakeoffColumnValue(doc, elem, groupColumn);
                }

                string key = string.Join("|", groupBy.Select(column => $"{column}={groupValues[column]}"));
                if (!groups.TryGetValue(key, out TakeoffAccumulator accumulator))
                {
                    accumulator = new TakeoffAccumulator
                    {
                        GroupValues = groupValues,
                        ParameterValues = includeParameters.ToDictionary(p => p, p => new HashSet<string>(StringComparer.OrdinalIgnoreCase)),
                        SampleElementId = GetElementIdString(elem)
                    };
                    groups[key] = accumulator;
                }

                accumulator.Count++;

                if (!quantityMode.Equals("Count", StringComparison.OrdinalIgnoreCase))
                {
                    if (TryGetQuantityValue(elem, quantityMode, out double quantityValue))
                        accumulator.Quantity += quantityValue;
                    else
                        quantityReadFailures++;
                }

                foreach (string parameterName in includeParameters)
                {
                    string parameterValue = GetTakeoffColumnValue(doc, elem, parameterName);
                    if (!string.IsNullOrEmpty(parameterValue))
                        accumulator.ParameterValues[parameterName].Add(parameterValue);
                }
            }

            var sortedGroups = groups.Values
                .OrderByDescending(group => group.Count)
                .ThenBy(group => string.Join("|", group.GroupValues.Values))
                .ToList();

            bool truncated = sortedGroups.Count > maxRows;
            var rows = new List<Dictionary<string, object>>();

            foreach (TakeoffAccumulator group in sortedGroups.Take(maxRows))
            {
                var row = new Dictionary<string, object>();
                foreach (string column in groupBy)
                    row[column] = group.GroupValues[column];

                foreach (string parameterName in includeParameters)
                    row[parameterName] = CollapseParameterValues(group.ParameterValues[parameterName]);

                row[countColumnName] = group.Count;
                if (!quantityMode.Equals("Count", StringComparison.OrdinalIgnoreCase))
                    row[quantityColumnName] = Math.Round(group.Quantity, GetQuantityDecimalPlaces(quantityMode));

                row["SampleId"] = group.SampleElementId;
                rows.Add(row);
            }

            var columns = new List<string>();
            columns.AddRange(groupBy);
            columns.AddRange(includeParameters);
            columns.Add(countColumnName);
            if (!quantityMode.Equals("Count", StringComparison.OrdinalIgnoreCase))
                columns.Add(quantityColumnName);
            columns.Add("SampleId");

            var notes = new List<string>
            {
                "This is a read-only PoC takeoff table generated from visible Revit element parameters.",
                "Units are always explicit for Thailand workflows: Count = ชิ้น, Length = ม., Area = ตร.ม., Volume = ลบ.ม.",
                "Length/Area/Volume are converted from Revit internal database units to metric units before returning the table."
            };

            if (quantityReadFailures > 0)
                notes.Add($"{quantityReadFailures} element(s) did not expose a readable {quantityMode} value.");

            if (truncated)
                notes.Add($"Rows were truncated to {maxRows}. Increase max_rows up to {HardTakeoffMaxRows} or group more narrowly.");

            if (!requestedQuantityMode.Equals(quantityMode, StringComparison.OrdinalIgnoreCase))
                notes.Add($"Requested quantity_mode '{requestedQuantityMode}' was normalized to '{quantityMode}'. Supported modes are Count, Length, Area, and Volume.");

            var totals = new Dictionary<string, object>
            {
                { countColumnName, totalMatched }
            };

            if (!quantityMode.Equals("Count", StringComparison.OrdinalIgnoreCase))
                totals[quantityColumnName] = Math.Round(sortedGroups.Sum(group => group.Quantity), GetQuantityDecimalPlaces(quantityMode));

            return new
            {
                status = "success",
                message = $"Quantity takeoff for {categoryString} in {scopeString}: {totalMatched} matched elements, {sortedGroups.Count} grouped rows.",
                category = categoryString,
                scope = scopeString,
                requested_quantity_mode = requestedQuantityMode,
                quantity_mode = quantityMode,
                quantity_unit = quantityUnit,
                unit_system = "Metric for Thailand",
                columns = columns,
                rows = rows,
                totals = totals,
                total_matched = totalMatched,
                total_rows = sortedGroups.Count,
                returned_rows = rows.Count,
                truncated = truncated,
                notes = notes
            };
        }

        private void AppendToHistory(string sender, string message)
        {
            txtHistory.Text += $"[{sender}]:\n{message}\n\n";
        }

        private void LoadSavedApiKey()
        {
            try
            {
                if (!File.Exists(ApiKeyStorePath))
                    return;

                byte[] protectedBytes = File.ReadAllBytes(ApiKeyStorePath);
                byte[] plainBytes = ProtectedData.Unprotect(protectedBytes, null, DataProtectionScope.CurrentUser);
                pwdApiKey.Password = Encoding.UTF8.GetString(plainBytes);
            }
            catch
            {
                pwdApiKey.Password = string.Empty;
            }
        }

        private void SaveApiKey(string apiKey)
        {
            try
            {
                string directory = Path.GetDirectoryName(ApiKeyStorePath);
                if (!Directory.Exists(directory))
                    Directory.CreateDirectory(directory);

                byte[] plainBytes = Encoding.UTF8.GetBytes(apiKey);
                byte[] protectedBytes = ProtectedData.Protect(plainBytes, null, DataProtectionScope.CurrentUser);
                File.WriteAllBytes(ApiKeyStorePath, protectedBytes);
            }
            catch
            {
                // Keep chat usable even if Windows profile storage is unavailable.
            }
        }

        private bool ConfirmUpdateRequest(GeminiFunctionCall functionCall)
        {
            var updatesArg = functionCall.Arguments?["updates"] as JArray;
            if (updatesArg == null || updatesArg.Count == 0)
                return false;

            var preview = new StringBuilder();
            preview.AppendLine("AI wants to update the Revit model.");
            preview.AppendLine();

            int index = 0;
            foreach (var token in updatesArg.Take(10))
            {
                index++;
                var update = token as JObject;
                preview.AppendLine($"{index}. Element {update?["element_id"]}: {update?["parameter_name"]} = {update?["new_value"]}");
            }

            if (updatesArg.Count > 10)
                preview.AppendLine($"...and {updatesArg.Count - 10} more update(s).");

            preview.AppendLine();
            preview.AppendLine("Proceed with this Transaction?");

            MessageBoxResult result = MessageBox.Show(
                preview.ToString(),
                "Confirm AI Model Update",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);

            return result == MessageBoxResult.Yes;
        }

        private void btnClear_Click(object sender, RoutedEventArgs e)
        {
            _geminiClient?.ClearHistory();
            _cancelRequested = true;
            _cancellationTokenSource?.Cancel();
            txtHistory.Text = "--- Chat History Cleared ---\n\n";
            txtStatus.Text = "Ready";
        }

        private void btnStop_Click(object sender, RoutedEventArgs e)
        {
            _cancelRequested = true;
            _cancellationTokenSource?.Cancel();
            txtStatus.Text = "Stopping...";
            btnStop.IsEnabled = false;
        }

        private void btnExport_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var dialog = new Microsoft.Win32.SaveFileDialog();
                dialog.FileName = "RevitAIChat_Export";
                dialog.DefaultExt = ".txt";
                dialog.Filter = "Text documents (.txt)|*.txt";
                if (dialog.ShowDialog() == true)
                {
                    System.IO.File.WriteAllText(dialog.FileName, txtHistory.Text);
                    MessageBox.Show("Exported chat history successfully!", "Export Chat", MessageBoxButton.OK, MessageBoxImage.Information);
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Export failed: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private string GetRevitContext()
        {
            if (_uiApp == null || _uiApp.ActiveUIDocument == null)
                return "The user is not currently in any active Revit document.";

            UIDocument uidoc = _uiApp.ActiveUIDocument;
            Document doc = uidoc.Document;

            string docName = doc.Title;
            int selectionCount = uidoc.Selection.GetElementIds().Count;
            string activeViewName = doc.ActiveView?.Name ?? "Unknown";

            return $"You are a Revit AI Assistant for a proof-of-concept add-in used in Thailand.\n- Active Document: {docName}\n- Active View: {activeViewName}\n- Currently Selected Elements: {selectionCount}\n\nUnit rules for every answer:\n- Always show units for numeric quantities.\n- Counts use ชิ้น.\n- Length uses ม.\n- Area uses ตร.ม.\n- Volume uses ลบ.ม.\n- Preserve Revit parameter display units exactly when the tool returns them as text.\n- If a value has no known unit, explicitly say that the unit is not available instead of omitting the unit.\n\nTool guidance:\n- Use RevitQuantityTakeoff for quantity takeoff, BOQ, schedules, counts grouped by type/family/level, or table-style summaries.\n- When the user asks to separate each individual element, call RevitQuantityTakeoff once with group_by ['ElementId','Type'] or ['ElementId','ElementName','Type']; do not loop through one tool call per element.\n- When presenting quantity takeoff results, always show units in the table header and summary: Count = ชิ้น, Length = ม., Area = ตร.ม., Volume = ลบ.ม.\n- Use RevitQueryElements for quick discovery/counting when the user does not need a table.\n- Use RevitGetElementData when the user asks about specific selected elements or Element IDs.\n\nSafety rules:\n- Prefer read-only tools first.\n- Do not guess Element IDs or parameter names.\n- Ask the user to clarify the category if a takeoff request is ambiguous.\n- RevitUpdateElement updates instance parameters only; type parameter updates are blocked by the host in this PoC.\n- The host will require user confirmation before committing any model update.\n- Do NOT use LaTeX math formatting (like $...$ or \\(...\\)). Use standard plain text for numbers and units.";
        }

        private string NormalizeQuantityMode(string quantityMode)
        {
            if (string.IsNullOrWhiteSpace(quantityMode))
                return "Count";

            if (quantityMode.Equals("Count", StringComparison.OrdinalIgnoreCase))
                return "Count";

            if (quantityMode.Equals("Length", StringComparison.OrdinalIgnoreCase))
                return "Length";

            if (quantityMode.Equals("Area", StringComparison.OrdinalIgnoreCase))
                return "Area";

            if (quantityMode.Equals("Volume", StringComparison.OrdinalIgnoreCase))
                return "Volume";

            return "Count";
        }

        private int ParseMaxRows(JToken token)
        {
            int maxRows = DefaultTakeoffMaxRows;
            if (token != null && int.TryParse(token.ToString(), out int parsedRows))
                maxRows = parsedRows;

            if (maxRows < 1)
                return DefaultTakeoffMaxRows;

            return Math.Min(maxRows, HardTakeoffMaxRows);
        }

        private List<string> GetStringArray(JToken token)
        {
            var values = new List<string>();
            if (token is JArray array)
            {
                foreach (JToken item in array)
                {
                    string value = item?.ToString();
                    if (!string.IsNullOrWhiteSpace(value))
                        values.Add(value.Trim());
                }
            }

            return values;
        }

        private string GetTakeoffColumnValue(Document doc, Element elem, string columnName)
        {
            if (elem == null || string.IsNullOrWhiteSpace(columnName))
                return string.Empty;

            if (columnName.Equals("Category", StringComparison.OrdinalIgnoreCase))
                return elem.Category?.Name ?? "Unknown";

            if (columnName.Equals("ElementId", StringComparison.OrdinalIgnoreCase))
                return GetElementIdString(elem);

            if (columnName.Equals("ElementName", StringComparison.OrdinalIgnoreCase))
                return elem.Name ?? "Unknown";

            if (columnName.Equals("Family", StringComparison.OrdinalIgnoreCase))
                return GetElementFamilyName(elem);

            if (columnName.Equals("Type", StringComparison.OrdinalIgnoreCase))
                return GetElementTypeName(doc, elem);

            if (columnName.Equals("Level", StringComparison.OrdinalIgnoreCase))
                return GetElementLevelName(doc, elem);

            Parameter parameter = FindParameterForRead(doc, elem, columnName);
            return GetParameterDisplayValue(parameter);
        }

        private string GetElementFamilyName(Element elem)
        {
            if (elem is FamilyInstance familyInstance && familyInstance.Symbol != null)
                return familyInstance.Symbol.FamilyName;

            if (elem is HostObject)
                return elem.Category?.Name ?? "System";

            return "System/Unknown";
        }

        private string GetElementTypeName(Document doc, Element elem)
        {
            if (elem == null)
                return "Unknown";

            ElementType elementType = doc.GetElement(elem.GetTypeId()) as ElementType;
            if (elementType != null)
                return elementType.Name;

            return elem.Name ?? "Unknown";
        }

        private string GetElementLevelName(Document doc, Element elem)
        {
            if (elem == null)
                return "Unknown";

            if (elem.LevelId != ElementId.InvalidElementId)
            {
                Element level = doc.GetElement(elem.LevelId);
                if (level != null)
                    return level.Name;
            }

            string[] levelParameterNames = { "Level", "Base Level", "Reference Level", "Schedule Level" };
            foreach (string parameterName in levelParameterNames)
            {
                Parameter parameter = elem.LookupParameter(parameterName);
                string value = GetParameterDisplayValue(parameter);
                if (!string.IsNullOrEmpty(value))
                    return value;
            }

            return "Unknown";
        }

        private Parameter FindParameterForRead(Document doc, Element elem, string parameterName)
        {
            if (elem == null || string.IsNullOrWhiteSpace(parameterName))
                return null;

            Parameter parameter = elem.LookupParameter(parameterName);
            if (parameter != null)
                return parameter;

            if (elem is FamilyInstance familyInstance && familyInstance.Symbol != null)
            {
                parameter = familyInstance.Symbol.LookupParameter(parameterName);
                if (parameter != null)
                    return parameter;
            }

            ElementType elementType = doc.GetElement(elem.GetTypeId()) as ElementType;
            return elementType?.LookupParameter(parameterName);
        }

        private bool TryGetQuantityValue(Element elem, string quantityMode, out double value)
        {
            value = 0;
            if (elem == null || string.IsNullOrWhiteSpace(quantityMode))
                return false;

            string[] parameterNames;
            if (quantityMode.Equals("Length", StringComparison.OrdinalIgnoreCase))
            {
                parameterNames = new[] { "Length", "Curve Length" };
            }
            else if (quantityMode.Equals("Area", StringComparison.OrdinalIgnoreCase))
            {
                parameterNames = new[] { "Area" };
            }
            else if (quantityMode.Equals("Volume", StringComparison.OrdinalIgnoreCase))
            {
                parameterNames = new[] { "Volume" };
            }
            else
            {
                return false;
            }

            foreach (string parameterName in parameterNames)
            {
                Parameter parameter = elem.LookupParameter(parameterName);
                if (parameter != null && parameter.StorageType == StorageType.Double && parameter.HasValue)
                {
                    value = ConvertInternalQuantityValue(parameter.AsDouble(), quantityMode);
                    return true;
                }
            }

            return false;
        }

        private double ConvertInternalQuantityValue(double internalValue, string quantityMode)
        {
            if (quantityMode.Equals("Length", StringComparison.OrdinalIgnoreCase))
                return UnitUtils.ConvertFromInternalUnits(internalValue, UnitTypeId.Meters);

            if (quantityMode.Equals("Area", StringComparison.OrdinalIgnoreCase))
                return UnitUtils.ConvertFromInternalUnits(internalValue, UnitTypeId.SquareMeters);

            if (quantityMode.Equals("Volume", StringComparison.OrdinalIgnoreCase))
                return UnitUtils.ConvertFromInternalUnits(internalValue, UnitTypeId.CubicMeters);

            return internalValue;
        }

        private string GetQuantityUnitLabel(string quantityMode)
        {
            if (quantityMode.Equals("Length", StringComparison.OrdinalIgnoreCase))
                return "ม.";

            if (quantityMode.Equals("Area", StringComparison.OrdinalIgnoreCase))
                return "ตร.ม.";

            if (quantityMode.Equals("Volume", StringComparison.OrdinalIgnoreCase))
                return "ลบ.ม.";

            return "ชิ้น";
        }

        private string GetQuantityColumnName(string quantityMode)
        {
            if (quantityMode.Equals("Length", StringComparison.OrdinalIgnoreCase))
                return "Length (ม.)";

            if (quantityMode.Equals("Area", StringComparison.OrdinalIgnoreCase))
                return "Area (ตร.ม.)";

            if (quantityMode.Equals("Volume", StringComparison.OrdinalIgnoreCase))
                return "Volume (ลบ.ม.)";

            return "Count (ชิ้น)";
        }

        private int GetQuantityDecimalPlaces(string quantityMode)
        {
            if (quantityMode.Equals("Length", StringComparison.OrdinalIgnoreCase))
                return 2;

            if (quantityMode.Equals("Area", StringComparison.OrdinalIgnoreCase))
                return 2;

            if (quantityMode.Equals("Volume", StringComparison.OrdinalIgnoreCase))
                return 3;

            return 0;
        }

        private string CollapseParameterValues(HashSet<string> values)
        {
            if (values == null || values.Count == 0)
                return string.Empty;

            if (values.Count == 1)
                return values.First();

            return "(varies)";
        }

        private string GetElementIdString(Element elem)
        {
#if REVIT2024_OR_GREATER
            return elem.Id.Value.ToString(CultureInfo.InvariantCulture);
#else
            return elem.Id.IntegerValue.ToString(CultureInfo.InvariantCulture);
#endif
        }

        private string GetParameterDisplayValue(Parameter parameter)
        {
            if (parameter == null || !parameter.HasValue)
                return string.Empty;

            string displayValue = parameter.AsValueString();
            if (!string.IsNullOrEmpty(displayValue))
                return displayValue;

            switch (parameter.StorageType)
            {
                case StorageType.String:
                    return parameter.AsString() ?? string.Empty;
                case StorageType.Integer:
                    return parameter.AsInteger().ToString(CultureInfo.InvariantCulture);
                case StorageType.Double:
                    return parameter.AsDouble().ToString(CultureInfo.InvariantCulture);
                case StorageType.ElementId:
                    return parameter.AsElementId().Value.ToString(CultureInfo.InvariantCulture);
                default:
                    return string.Empty;
            }
        }

        private bool TrySetDoubleParameter(Parameter parameter, string newValue)
        {
            if (parameter.SetValueString(newValue))
                return true;

            if (!double.TryParse(newValue, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsedValue) &&
                !double.TryParse(newValue, out parsedValue))
            {
                return false;
            }

            return parameter.Set(parsedValue);
        }
    }
}
