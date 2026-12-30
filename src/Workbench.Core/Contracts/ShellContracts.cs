namespace Workbench.Core.Contracts
{
    public enum WorkbenchTheme
    {
        Light = 0,
        Dark = 1
    }

    public enum WorkbenchRenderMode
    {
        SoftwareOnly = 0,
        Default = 1
    }

    /// <summary>
    /// 全部 9 个工作台页面标识（UsedBlocks 为第 9 页，预留给 M3 迁入）。
    /// </summary>
    public enum WorkbenchPageId
    {
        Overview = 1,
        Nand = 2,
        Bake = 3,
        Todo = 4,
        Dppm = 5,
        Usage = 6,
        Links = 7,
        Settings = 8,
        UsedBlocks = 9
    }

    public enum NoticeTone
    {
        Info = 0,
        Success = 1,
        Warning = 2,
        Error = 3
    }

    public sealed class UserPreferences
    {
        public WorkbenchTheme Theme { get; set; } = WorkbenchTheme.Light;
        public bool SidebarCollapsed { get; set; }

        public UserPreferences Clone()
        {
            return new UserPreferences
            {
                Theme = Theme,
                SidebarCollapsed = SidebarCollapsed
            };
        }
    }

    public interface IPreferencesStore
    {
        string FilePath { get; }
        UserPreferences Load();
        void Save(UserPreferences preferences);
    }
}
