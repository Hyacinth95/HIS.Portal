using Avalonia;
namespace Avalonia {
  public static class Round33PlatformDetectCompat {
    public static AppBuilder UsePlatformDetect(this AppBuilder b) => b.UseWin32().UseSkia().UseHarfBuzz();
  }
}
