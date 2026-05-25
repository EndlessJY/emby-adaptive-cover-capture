using Emby.Web.GenericEdit.Common;
using MediaBrowser.Common;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Model.Plugins;
using System;
using System.Linq;

namespace AdaptiveCoverCapture
{
    public class Plugin : BasePluginSimpleUI<PluginOptions>
    {
        public static Plugin Instance { get; private set; }

        private readonly Guid _id = new Guid("ed0dc0d8-b776-4af4-a944-e036e0f1b115");
        private readonly ILibraryManager _libraryManager;

        public Plugin(IApplicationHost applicationHost, IApplicationPaths applicationPaths,
            ILibraryManager libraryManager) : base(applicationHost)
        {
            Instance = this;
            _libraryManager = libraryManager;
        }

        public PluginOptions CurrentOptions => GetOptions();

        public override Guid Id => _id;
        public override string Name => "自适应封面补全";
        public override string Description => "为缺失或失效封面的视频自适应截帧并保存到 Emby 内部 metadata。";

        protected override void OnCreatePageInfo(PluginPageInfo pageInfo)
        {
            pageInfo.Name = Name;
            pageInfo.DisplayName = "自适应封面补全";
            pageInfo.EnableInMainMenu = true;
            pageInfo.MenuIcon = "image";

            base.OnCreatePageInfo(pageInfo);
        }

        protected override PluginOptions OnBeforeShowUI(PluginOptions options)
        {
            options.LibraryList = _libraryManager.GetVirtualFolders()
                .Where(folder => !string.IsNullOrWhiteSpace(folder.ItemId))
                .OrderBy(folder => folder.Name)
                .Select(folder => new EditorSelectOption
                {
                    Value = folder.ItemId,
                    Name = folder.Name,
                    IsEnabled = true
                })
                .ToList();

            return base.OnBeforeShowUI(options);
        }
    }
}
