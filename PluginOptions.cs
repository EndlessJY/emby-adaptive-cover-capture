using Emby.Web.GenericEdit;
using Emby.Web.GenericEdit.Common;
using MediaBrowser.Model.Attributes;
using System.Collections.Generic;
using System.ComponentModel;

namespace AdaptiveCoverCapture
{
    public enum SpeedMode
    {
        保守,
        均衡,
        快速
    }

    public class PluginOptions : EditableOptionsBase
    {
        [DisplayName("自适应封面补全")]
        public override string EditorTitle => "自适应封面补全";

        [DisplayName("启用自动补封面")]
        [Description("关闭后计划任务会直接退出。")]
        [Required]
        public bool Enabled { get; set; } = true;

        [Browsable(false)]
        public List<EditorSelectOption> LibraryList { get; set; } = new List<EditorSelectOption>();

        [DisplayName("媒体库范围")]
        [Description("不选择任何媒体库时表示全部媒体库；选择一个或多个媒体库时只处理选中范围。")]
        [SelectItemsSource(nameof(LibraryList))]
        [EditMultilSelect]
        public string LibraryIds { get; set; } = "";

        [DisplayName("只处理 STRM")]
        [Description("默认只处理 .strm，避免误扫本地电影库。")]
        [Required]
        public bool OnlyStrm { get; set; } = true;

        [DisplayName("处理失效封面")]
        [Description("已有 Primary 但图片文件不存在时，也重新生成封面。")]
        [Required]
        public bool RepairBrokenPrimary { get; set; } = true;

        [DisplayName("补文件夹封面")]
        [Description("视频封面处理完成后，为缺少 Primary 的文件夹从子视频、子文件夹、同级视频或最近父级文件夹借用已有封面。")]
        [Required]
        public bool FillFolderPrimary { get; set; } = true;

        [DisplayName("截图失败后借图兜底")]
        [Description("视频所有截图位置都失败时，从同文件夹视频、父文件夹、同系列视频或祖先文件夹借用已有封面，避免最终仍为空封面。")]
        [Required]
        public bool FallbackVideoPrimary { get; set; } = true;

        [DisplayName("速度模式")]
        [Description("不需要填写线程数或等待时间；插件会根据成功率、超时、EOF、403/429/5xx 自动升降速。")]
        [Required]
        public SpeedMode SpeedMode { get; set; } = SpeedMode.均衡;

        [DisplayName("截图位置百分比")]
        [Description("按顺序尝试，逗号分隔。默认 10,30,50,70。")]
        [Required]
        public string CapturePositions { get; set; } = "10,30,50,70";

        [DisplayName("FFmpeg 路径")]
        [Description("Emby Docker 常见路径是 /bin/ffmpeg。留空使用 /bin/ffmpeg。")]
        public string FfmpegPath { get; set; } = "/bin/ffmpeg";

        [DisplayName("排除关键字")]
        [Description("视频路径或标题包含这些关键字时跳过，多个用逗号分隔。")]
        public string ExcludeKeywords { get; set; } = "";
    }
}
