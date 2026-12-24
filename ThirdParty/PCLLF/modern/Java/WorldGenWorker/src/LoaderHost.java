// SPDX-License-Identifier: MPL-2.0
package org.pcllf.world;

import java.lang.reflect.*;
import java.nio.file.*;
import java.util.*;
import java.util.function.Consumer;

/** Explicit opt-in only. Loader initialization and all scratch paths are local to the child process. */
final class LoaderHost {
    final ClassLoader classes;
    private final Object fabric;
    private final Object resolver;
    private final Class<?> mappingApi;
    private final boolean translate;
    private final boolean neo;
    private Object neoContext;
    LoaderHost() throws ReflectiveOperationException {
        String loader=System.getProperty("pcllf.world.loader","");
        neo=loader.equals("neoforge");
        if(loader.equals("fabric")) {
            var env=Class.forName("net.fabricmc.api.EnvType");
            var knot=Class.forName("net.fabricmc.loader.impl.launch.knot.Knot");
            Object launch=knot.getConstructor(env).newInstance(env.getField("SERVER").get(null));
            classes=(ClassLoader)knot.getMethod("init",String[].class).invoke(launch,(Object)new String[0]);
            Thread.currentThread().setContextClassLoader(classes);
            fabric=Class.forName("net.fabricmc.loader.impl.FabricLoaderImpl").getField("INSTANCE").get(null);
            resolver=fabric.getClass().getMethod("getMappingResolver").invoke(fabric);
            mappingApi=Class.forName("net.fabricmc.loader.api.MappingResolver");
            translate="intermediary".equals(mappingApi.getMethod("getCurrentRuntimeNamespace").invoke(resolver));
        } else if(neo) {
            // FML 10+ publishes the named game classes on its own transformed class loader.
            Class<?> entry=Class.forName("net.neoforged.fml.startup.Entrypoint");
            Class<?> dist=Class.forName("net.neoforged.api.distmarker.Dist");
            Method bootstrap=entry.getDeclaredMethod("startup",String[].class,boolean.class,dist,boolean.class);
            bootstrap.setAccessible(true);
            String[] args={"--gameDir",Path.of(".").toAbsolutePath().normalize().toString(),
                "--fml.neoForgeVersion",System.getProperty("pcllf.world.neo"),
                "--fml.mcVersion",System.getProperty("pcllf.world.mc"),
                "--fml.neoFormVersion",System.getProperty("pcllf.world.neoform")};
            // Use the installed patched client, but skip the graphics bootstrap and game entrypoint.
            neoContext=bootstrap.invoke(null,args,true,dist.getField("CLIENT").get(null),false);
            Object fml=neoContext.getClass().getMethod("loader").invoke(neoContext);
            classes=(ClassLoader)fml.getClass().getMethod("getCurrentClassLoader").invoke(fml);
            Thread.currentThread().setContextClassLoader(classes);
            fabric=null;resolver=null;mappingApi=null;translate=false;
        } else {
            classes=Thread.currentThread().getContextClassLoader();
            fabric=null;resolver=null;mappingApi=null;translate=false;
        }
    }
    boolean translates() {return translate;}
    String name(String actual) throws ReflectiveOperationException {
        return translate ? (String)mappingApi.getMethod("mapClassName",String.class,String.class).invoke(resolver,"official",actual) : actual;
    }
    String member(boolean method,String owner,String name,String desc) throws ReflectiveOperationException {
        return (String)mappingApi.getMethod(method?"mapMethodName":"mapFieldName",String.class,String.class,String.class,String.class)
            .invoke(resolver,"official",owner,name,desc);
    }
    void initializeMods() throws ReflectiveOperationException {
        if(neo) {
            var loader=Class.forName("net.neoforged.neoforge.server.loading.ServerModLoader",true,classes);
            loader.getMethod("load",boolean.class).invoke(null,true);
            if(Boolean.TRUE.equals(loader.getMethod("hasErrors").invoke(null))) throw new IllegalStateException("Mod loading failed");
            return;
        }
        if(fabric==null) return;
        fabric.getClass().getMethod("prepareModInit",Path.class,Object.class).invoke(fabric,Path.of(".").toAbsolutePath(),null);
        initialize("main","net.fabricmc.api.ModInitializer","onInitialize");
        initialize("server","net.fabricmc.api.DedicatedServerModInitializer","onInitializeServer");
    }
    void close() {
        if(neoContext instanceof AutoCloseable context) {
            try {context.close();} catch(Exception ignored) { }
        }
    }
    private void initialize(String point,String contract,String method) throws ReflectiveOperationException {
        var type=Class.forName(contract,true,classes);
        var target=type.getMethod(method);
        Consumer<Object> action=mod->{
            try {target.invoke(mod);}
            catch(ReflectiveOperationException ex) {throw new IllegalStateException(ex);}
        };
        fabric.getClass().getMethod("invokeEntrypoints",String.class,Class.class,Consumer.class).invoke(fabric,point,type,action);
    }
}
