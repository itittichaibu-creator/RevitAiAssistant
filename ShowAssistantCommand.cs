using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using RevitAiAssistant.UI;

namespace RevitAiAssistant
{
    [Transaction(TransactionMode.Manual)]
    public class ShowAssistantCommand : IExternalCommand
    {
        // Keep a static reference so we don't open multiple windows
        private static ChatWindow _chatWindow;

        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            // Initialize the external event framework for API calls from the modeless window
            API.RevitEvent.Initialize();

            if (_chatWindow == null || !_chatWindow.IsLoaded)
            {
                _chatWindow = new ChatWindow(commandData.Application);
                _chatWindow.Show();
            }
            else
            {
                _chatWindow.Activate();
            }

            return Result.Succeeded;
        }
    }
}
