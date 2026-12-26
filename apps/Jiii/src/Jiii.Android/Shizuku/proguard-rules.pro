# Loaded by Shizuku using the APK's class loader, outside the managed app process.
-keep class io.jiii.shizuku.SelfPermissionService { public <init>(android.content.Context); }
-keep class io.jiii.shizuku.ShizukuBridge { public static *; }
-keep class rikka.shizuku.ShizukuProvider { public <init>(); }
-keepnames class moe.shizuku.api.BinderContainer
-keepclassmembers class moe.shizuku.api.BinderContainer { public static final android.os.Parcelable$Creator CREATOR; }
