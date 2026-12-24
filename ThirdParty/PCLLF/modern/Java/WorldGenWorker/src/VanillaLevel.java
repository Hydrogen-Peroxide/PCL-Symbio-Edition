// SPDX-License-Identifier: MPL-2.0
package org.pcllf.world;

import java.io.*;
import java.lang.reflect.*;
import java.nio.file.*;
import java.util.*;
import java.util.concurrent.*;
import java.util.function.BooleanSupplier;
import java.util.zip.*;

/** Offline test-world host. Never starts the dedicated server, networking, a client window or a game loop. */
final class VanillaLevel implements AutoCloseable {
    private static final String SERVER="server.MinecraftServer", TEST="gametest.framework.GameTestServer";
    private static final String WORLD="world.level.", GEN=WORLD+"levelgen.", STORE=WORLD+"storage.";
    private static final String LOADER="server.WorldLoader", CTX=LOADER+"$DataLoadContext";
    private static final String DIM=GEN+"WorldDimensions", CONFIG=WORLD+"WorldDataConfiguration";
    private static final String RULES=WORLD+"gamerules.GameRules", PERMISSIONS="server.permissions.PermissionSet";
    private static final String SERIAL=WORLD+"chunk.storage.SerializableChunkData",CACHE="server.level.ServerChunkCache";
    private final GameSymbols api;
    private final Object server,level,chunkSource;
    private final long seed;
    private final boolean modern;
    private final boolean serial;
    private final Object features;
    private int count;
    private final LinkedHashMap<Long,byte[]> regions=new LinkedHashMap<>(256,.75f,true);
    private long cacheBytes;

    VanillaLevel(Path mappings,long seed,int dimension) throws Exception {
        this.seed=seed;
        api=new GameSymbols(mappings);
        api.call("SharedConstants",null,"tryDetectVersion");
        api.call("server.Bootstrap",null,"bootStrap");
        api.loader.initializeMods();
        modern=api.has(STORE+"LevelDataAndDimensions$WorldDataAndGenSettings");
        serial=api.has(SERIAL);
        Object storage=api.call(STORE+"LevelStorageSource",null,"createDefault",Path.of("."));
        Object access=api.call(STORE+"LevelStorageSource",storage,"createAccess","preview");
        Object packs=api.call("server.packs.repository.ServerPacksSource",null,"createPackRepository",access);
        Object packConfig=api.make(LOADER+"$PackConfig",packs,api.field(CONFIG,"DEFAULT"),false,true);
        Object permission=api.has(PERMISSIONS) ? api.field(PERMISSIONS,"ALL_PERMISSIONS") : Integer.valueOf(2);
        Object init=api.make(LOADER+"$InitConfig",packConfig,api.field("commands.Commands$CommandSelection","INTEGRATED"),permission);
        Object makeData=api.factory(LOADER+"$WorldDataSupplier",(o,m,a)->worldData(a[0]));
        Object makeStem=api.factory(LOADER+"$ResultFactory",(o,m,a)->api.make("server.WorldStem",a));
        Object stem=((CompletableFuture<?>)api.call(LOADER,null,"load",init,makeData,makeStem,
            ForkJoinPool.commonPool(),(Executor)Runnable::run)).get(70,TimeUnit.SECONDS);
        Thread owner=Thread.currentThread();
        Object host;
        try {host=api.make(TEST,owner,access,packs,stem,Optional.empty(),false,1);}
        catch(NoSuchMethodException old) {
            try {host=api.make(TEST,owner,access,packs,stem,Optional.empty(),false);}
            catch(NoSuchMethodException legacy) {host=api.make(TEST,owner,access,packs,stem,List.of(),api.field("core.BlockPos","ZERO"));}
        }
        server=host;
        api.call(SERVER,server,"initServer");
        String key=dimension<0 ? "NETHER" : dimension>0 ? "END" : "OVERWORLD";
        level=api.call(SERVER,server,"getLevel",api.field(WORLD+"Level",key));
        if(level==null || ((Long)api.call(WORLD+"WorldGenLevel",level,"getSeed"))!=seed)
            throw new IOException("World initialization failed");
        chunkSource=api.call("server.level.ServerLevel",level,"getChunkSource");
        var status=WORLD+"chunk.status.ChunkStatus";
        features=api.field(api.has(status)?status:WORLD+"chunk.ChunkStatus","FEATURES");
    }

    private Object worldData(Object context) throws ReflectiveOperationException {
        Object registries,dimensions=api.call(CTX,context,"datapackDimensions");
        try {registries=api.call(CTX,context,"datapackWorldRegistries");}
        catch(NoSuchMethodException old) {registries=api.call(CTX,context,"datapackWorldgen");}
        var dims=api.call(GEN+"presets.WorldPresets",null,"createNormalWorldDimensions",registries);
        var levelStem=api.field("core.registries.Registries","LEVEL_STEM");
        Object registry;
        try {registry=api.call("core.RegistryAccess",dimensions,"lookupOrThrow",levelStem);}
        catch(NoSuchMethodException legacy) {registry=api.call("core.RegistryAccess",dimensions,"registryOrThrow",levelStem);}
        var baked=api.call(DIM,dims,"bake",registry);
        var current=api.call(CTX,context,"dataConfiguration");
        var mode=api.field(WORLD+"GameType","SURVIVAL");
        var options=api.make(GEN+"WorldOptions",seed,true,false);
        Object settings;
        if(api.has(WORLD+"LevelSettings$DifficultySettings")) {
            settings=api.make(WORLD+"LevelSettings","Preview",mode,api.field(WORLD+"LevelSettings$DifficultySettings","DEFAULT"),false,current);
        } else {
            String rulesType=api.has(RULES) ? RULES : WORLD+"GameRules";
            Object rules;
            try {rules=api.make(rulesType);}
            catch(NoSuchMethodException newer) {rules=api.make(rulesType,api.call(CONFIG,current,"enabledFeatures"));}
            settings=api.make(WORLD+"LevelSettings","Preview",mode,false,api.field("world.Difficulty","NORMAL"),false,rules,current);
        }
        var property=api.call(DIM+"$Complete",baked,"specialWorldProperty");
        var lifecycle=api.call(DIM+"$Complete",baked,"lifecycle");
        Object data;
        if(modern) {
            var primary=api.make(STORE+"PrimaryLevelData",settings,property,lifecycle);
            var gen=api.make(GEN+"WorldGenSettings",options,dims);
            data=api.make(STORE+"LevelDataAndDimensions$WorldDataAndGenSettings",primary,gen);
        } else data=api.make(STORE+"PrimaryLevelData",settings,options,property,lifecycle);
        return api.make(LOADER+"$DataLoadOutput",data,api.call(DIM+"$Complete",baked,"dimensionsRegistryAccess"));
    }

    byte[] chunk(int x,int z) throws ReflectiveOperationException,IOException {
        long key=((long)x<<32)|(z&0xffffffffL);
        byte[] cached=regions.get(key);
        if(cached!=null) return cached;
        // Schedule neighbouring features on the same ServerChunkCache. Vanilla owns cross-chunk
        // structure/lighting dependencies. Getting a FULL center pumps its main-thread executor.
        for(int dz=-1;dz<=1;dz++) for(int dx=-1;dx<=1;dx++) {
            if(dx==0 && dz==0) continue;
            long adjacent=((long)(x+dx)<<32)|((z+dz)&0xffffffffL);
            if(!regions.containsKey(adjacent))
                api.call(CACHE,chunkSource,"getChunkFuture",x+dx,z+dz,features,true);
        }
        var full=api.call(WORLD+"Level",level,"getChunk",x,z);
        Object data=serial ? api.call(SERIAL,api.call(SERIAL,null,"copyOf",level,full),"write") :
            api.call(WORLD+"chunk.storage.ChunkSerializer",null,"write",level,full);
        var buffer=new ByteArrayOutputStream(32768);
        try(var out=new DataOutputStream(new DeflaterOutputStream(buffer))) {api.call("nbt.NbtIo",null,"write",data,out);}
        byte[] bytes=buffer.toByteArray();
        regions.put(key,bytes);
        cacheBytes+=bytes.length;
        while(regions.size()>256 || cacheBytes>32*1024*1024) {
            var it=regions.values().iterator();
            cacheBytes-=it.next().length;
            it.remove();
        }
        if((++count&7)==0) {
            // No game loop is running. Drain vanilla unload work and expired tickets between batches.
            api.call(WORLD+"chunk.ChunkSource",chunkSource,"tick",(BooleanSupplier)()->true,false);
            for(int i=0;i<256 && Boolean.TRUE.equals(api.call(CACHE,chunkSource,"pollTask"));i++) { }
        }
        return bytes;
    }
    @Override public void close() {
        try {api.call(SERVER,server,"close");}
        catch(ReflectiveOperationException ignored) { /* scratch directory will be deleted by the parent */ }
        finally {api.loader.close();}
    }
}
