using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace IwoBridge.Wpf.Views
{
    /// <summary>Вкладка «Копирование»: позиционирование вывода после разметки.</summary>
    public partial class CopyPage : UserControl
    {
        public CopyPage()
        {
            InitializeComponent();
        }

        private void RevealOutput(object sender, DependencyPropertyChangedEventArgs e)
        {
            if ((bool)e.NewValue && sender is FrameworkElement panel)
            {
                // Дождаться разметки. На маленьком окне показать начало результата, не отбирая фокус у клавиатуры.
                Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
                {
                    if (panel.IsVisible && panel.ActualHeight > 0 && CopyScroll.ViewportHeight > 0)
                    {
                        panel.BringIntoView(new Rect(0, 0, panel.ActualWidth,
                            Math.Min(panel.ActualHeight, CopyScroll.ViewportHeight)));
                    }
                }));
            }
        }
    }
}
