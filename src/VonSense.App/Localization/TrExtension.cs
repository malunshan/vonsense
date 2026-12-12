using Avalonia;
using Avalonia.Data;
using Avalonia.Threading;
using VonSense.Core.Localization;

namespace VonSense.App.Localization;

/// <summary>
/// 响应式多语言 XAML 标记扩展（{loc:Tr Key}），零反射且支持 Avalonia 编译绑定与实时热切换。
/// </summary>
public sealed class TrExtension
{
    public TrExtension()
    {
    }

    public TrExtension(string key) => Key = key;

    public string Key { get; set; } = string.Empty;

    public IBinding ProvideValue(IServiceProvider serviceProvider) =>
        new LocalizedStringObservable(Key).ToBinding();

    private sealed class LocalizedStringObservable(string key) : IObservable<string>
    {
        public IDisposable Subscribe(IObserver<string> observer)
        {
            observer.OnNext(AppLocalization.GetString(key));
            EventHandler handler = (_, _) =>
            {
                var value = AppLocalization.GetString(key);
                if (Dispatcher.UIThread.CheckAccess())
                {
                    observer.OnNext(value);
                }
                else
                {
                    Dispatcher.UIThread.Post(() => observer.OnNext(value));
                }
            };

            AppLocalization.LanguageChanged += handler;
            return new Unsubscriber(handler);
        }

        private sealed class Unsubscriber(EventHandler handler) : IDisposable
        {
            private EventHandler? _handler = handler;

            public void Dispose()
            {
                var h = Interlocked.Exchange(ref _handler, null);
                if (h is not null)
                {
                    AppLocalization.LanguageChanged -= h;
                }
            }
        }
    }
}
