using Unicord.Universal.Controls.Messages;
using Unicord.Universal.Extensions;
using Unicord.Universal.Pages;
using Windows.UI.Xaml;
using MUXC = Microsoft.UI.Xaml.Controls;

namespace Unicord.Universal.Controls.Flyouts
{
    public sealed partial class MessageContextFlyout : MUXC.CommandBarFlyout
    {
        public MessageContextFlyout()
        {
            this.InitializeComponent();
        }

        // todo: is there a less shit way of doing this?
        private void AddReactionButton_Click(object sender, RoutedEventArgs e)
        {
            this.Hide();
            var model = (this.Target as FrameworkElement)?.DataContext as Models.Messages.MessageViewModel
                        ?? this.Target?.FindParent<MessageControl>()?.MessageViewModel;
            var page = this.Target?.FindParent<ChannelPage>();
            if (model != null)
                page?.ShowReactionPicker(model);
        }

        // HACK
        private void HideOnClick(object sender, RoutedEventArgs e)
        {
            this.Hide();
        }
    }
}
