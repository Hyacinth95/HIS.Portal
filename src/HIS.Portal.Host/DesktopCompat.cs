using Avalonia;
namespace Avalonia {
  public static class AppBuilderDesktopCompat {
    public static AppBuilder UsePlatformDetectCompat(this AppBuilder b) => b.UseWin32().UseSkia().UseHarfBuzz();
  }
}
