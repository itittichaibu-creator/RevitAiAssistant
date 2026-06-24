using System;
using System.Reflection;
using Autodesk.Revit.UI;

namespace RevitAiAssistant
{
    public class App : IExternalApplication
    {
        public Result OnStartup(UIControlledApplication application)
        {
            // Create Ribbon Panel
            string tabName = "MTC AI";
            try
            {
                application.CreateRibbonTab(tabName);
            }
            catch (Exception)
            {
                // Tab might already exist
            }

            RibbonPanel panel = application.CreateRibbonPanel(tabName, "Gemini Assistant");

            // Add button
            string assemblyPath = Assembly.GetExecutingAssembly().Location;
            PushButtonData buttonData = new PushButtonData(
                "btnShowAiAssistant",
                "AI Assistant",
                assemblyPath,
                "RevitAiAssistant.ShowAssistantCommand");

            PushButton button = panel.AddItem(buttonData) as PushButton;
            button.ToolTip = "Show Gemini AI Assistant Panel";

            // TODO: Register Dockable Pane here

            return Result.Succeeded;
        }

        public Result OnShutdown(UIControlledApplication application)
        {
            return Result.Succeeded;
        }
    }
}
