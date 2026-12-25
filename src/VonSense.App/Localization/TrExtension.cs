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

    public BindingBase ProvideValue(IServiceProvider serviceProvider) =>
        new LocalizedStringObservable(Key).ToBinding();

    private sealed class LocalizedStringObservable(string key) : IObservable<string>
    {
        public IDisposable Subscribe(IObserver<string> observer)
        {
            observer.OnNext(AppLocalization.GetString(key));
            return AppLocalization.SubscribeWeak(observer, key, static (obs, resourceKey) =>
            {
                var value = AppLocalization.GetString(resourceKey);
                if (Dispatcher.UIThread.CheckAccess())
                {
                    obs.OnNext(value);
                }
                else
                {
                    Dispatcher.UIThread.Post(() => obs.OnNext(value));
                }
            });
        }
    }
}
