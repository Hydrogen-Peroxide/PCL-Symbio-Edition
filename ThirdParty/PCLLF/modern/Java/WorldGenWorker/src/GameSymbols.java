// SPDX-License-Identifier: MPL-2.0
package org.pcllf.world;

import java.io.BufferedReader;
import java.io.IOException;
import java.lang.reflect.*;
import java.nio.file.*;
import java.util.*;
import java.util.concurrent.ConcurrentHashMap;

/** Read only the official named -> runtime symbols we use. No game class rewriting or bundled mappings. */
final class GameSymbols {
    private final Map<String,String> classes=new HashMap<>();
    private final Map<String,String> fields=new HashMap<>();
    private final Map<String,Set<String>> methods=new HashMap<>();
    private final Map<String,Method> bound=new ConcurrentHashMap<>();
    private final boolean mapped;
    final LoaderHost loader;
    private record Member(String owner,String key,String alias,String type,String args) {}
    private static final String PREFIX="net.minecraft.";
    private static final Set<String> PACKAGES=Set.of(
        "SharedConstants","server.Bootstrap","world.level.storage.LevelStorageSource",
        "world.level.storage.LevelStorageSource$LevelStorageAccess","server.packs.repository.ServerPacksSource",
        "world.level.WorldDataConfiguration","server.permissions.PermissionSet","commands.Commands$CommandSelection",
        "server.WorldLoader","server.WorldLoader$DataLoadContext","world.level.levelgen.presets.WorldPresets",
        "core.RegistryAccess","core.registries.Registries","world.level.levelgen.WorldDimensions",
        "world.level.levelgen.WorldDimensions$Complete","world.level.GameType","world.Difficulty",
        "world.level.LevelSettings$DifficultySettings","gametest.framework.GameTestServer","core.BlockPos",
        "server.MinecraftServer","world.level.Level","server.level.ServerLevel","server.level.ServerChunkCache",
        "world.level.chunk.storage.SerializableChunkData","world.level.chunk.storage.ChunkSerializer","nbt.NbtIo",
        "world.level.chunk.status.ChunkStatus","world.level.chunk.ChunkStatus","server.level.ChunkResult",
        "world.level.storage.PrimaryLevelData","world.level.GameRules","world.level.gamerules.GameRules",
        "world.level.storage.WorldData","server.packs.repository.PackRepository","util.thread.BlockableEventLoop",
        "world.level.WorldGenLevel","world.level.chunk.ChunkSource"
    );

    GameSymbols(Path mapping) throws IOException,ReflectiveOperationException {
        loader=new LoaderHost();
        mapped=mapping!=null;
        if(!mapped) return;
        if(Files.size(mapping)>64*1024*1024) throw new IOException("Mapping too large");
        List<Member> remap=new ArrayList<>();
        try(BufferedReader reader=Files.newBufferedReader(mapping)) {
            String owner=null;
            for(String line;(line=reader.readLine())!=null;) {
                if(line.isEmpty() || line.charAt(0)=='#') continue;
                boolean member=line.charAt(0)==' ';
                if(member && owner==null) continue;
                int arrow=line.lastIndexOf(" -> ");
                if(arrow<0) continue;
                if(!member) {
                    String name=line.substring(0,arrow);
                    classes.put(name,line.substring(arrow+4,line.length()-1));
                    owner=name.startsWith(PREFIX) && PACKAGES.contains(name.substring(PREFIX.length())) ? name.substring(PREFIX.length()) : null;
                    continue;
                }
                int start=line.indexOf(' ',4)+1;
                if(start<=4 || start>=arrow) continue;
                int args=line.indexOf('(',start);
                String type=line.substring(4,start-1);
                type=type.substring(type.lastIndexOf(':')+1);
                if(args<0) {
                    String key=owner+"."+line.substring(start,arrow);
                    String alias=line.substring(arrow+4);
                    if(loader.translates()) remap.add(new Member(owner,key,alias,type,null));
                    else fields.put(key,alias);
                }
                else {
                    int end=line.indexOf(')',args);
                    if(end<0) continue;
                    int count=end==args+1 ? 0 : 1;
                    for(int i=args;i<end;i++) if(line.charAt(i)==',') count++;
                    String key=owner+"."+line.substring(start,args)+"/"+count;
                    if(loader.translates()) remap.add(new Member(owner,key,line.substring(arrow+4),type,line.substring(args+1,end)));
                    else methods.computeIfAbsent(key,k->new LinkedHashSet<>()).add(line.substring(arrow+4));
                }
            }
        }
        for(Member m:remap) {
            String desc=descriptor(m.type);
            boolean method=m.args!=null;
            if(method) {
                StringBuilder arguments=new StringBuilder("(");
                if(!m.args.isEmpty()) for(String t:m.args.split(",")) arguments.append(descriptor(t));
                desc=arguments.append(")").append(desc).toString();
            }
            String alias=loader.member(method,classes.get(PREFIX+m.owner),m.alias,desc);
            if(method) methods.computeIfAbsent(m.key,k->new LinkedHashSet<>()).add(alias);
            else fields.put(m.key,alias);
        }
    }
    private String descriptor(String type) {
        if(type.endsWith("[]")) return "["+descriptor(type.substring(0,type.length()-2));
        return switch(type) {
            case "void" -> "V"; case "boolean" -> "Z"; case "int" -> "I"; case "long" -> "J";
            case "byte" -> "B"; case "char" -> "C"; case "short" -> "S"; case "float" -> "F"; case "double" -> "D";
            default -> "L"+classes.getOrDefault(type,type).replace('.','/')+";";
        };
    }
    boolean has(String owner) {
        if(mapped) return classes.containsKey(PREFIX+owner);
        try {type(owner);return true;} catch(ClassNotFoundException ex) {return false;}
    }
    Class<?> type(String name) throws ClassNotFoundException {
        String full=PREFIX+name;
        try {return Class.forName(loader.name(classes.getOrDefault(full,full)),false,loader.classes);}
        catch(ClassNotFoundException ex) {throw ex;}
        catch(ReflectiveOperationException ex) {throw new ClassNotFoundException(full,ex);}
    }
    Object field(String owner,String name) throws ReflectiveOperationException {
        Field f=type(owner).getDeclaredField(fields.getOrDefault(owner+"."+name,name));
        f.setAccessible(true);
        return f.get(null);
    }
    private static boolean accepts(Class<?>[] parameters,Object[] args) {
        if(parameters.length!=args.length) return false;
        for(int i=0;i<parameters.length;i++) {
            Class<?> p=parameters[i];
            Object a=args[i];
            if(p.isInstance(a) || p==int.class && a instanceof Integer || p==boolean.class && a instanceof Boolean ||
                p==long.class && a instanceof Long || p==float.class && a instanceof Float) continue;
            return false;
        }
        return true;
    }
    Object make(String owner,Object... args) throws ReflectiveOperationException {
        for(Constructor<?> c:type(owner).getDeclaredConstructors()) {
            if(!accepts(c.getParameterTypes(),args)) continue;
            c.setAccessible(true);
            return c.newInstance(args);
        }
        throw new NoSuchMethodException(owner+" constructor/"+args.length);
    }
    Object call(String owner,Object instance,String name,Object... args) throws ReflectiveOperationException {
        String key=owner+"."+name+"/"+args.length;
        Method found=bound.get(key);
        if(found==null || !accepts(found.getParameterTypes(),args)) {
            Set<String> aliases=methods.getOrDefault(key,Set.of(name));
            for(Method m:type(owner).getDeclaredMethods()) {
                if(m.isBridge() || !aliases.contains(m.getName()) || Modifier.isStatic(m.getModifiers())!=(instance==null) ||
                    !accepts(m.getParameterTypes(),args)) continue;
                m.setAccessible(true);
                bound.put(key,m);
                found=m;
                break;
            }
        }
        if(found==null || !accepts(found.getParameterTypes(),args)) throw new NoSuchMethodException(key);
        return found.invoke(instance,args);
    }
    Object factory(String owner,InvocationHandler handler) throws ReflectiveOperationException {
        return Proxy.newProxyInstance(loader.classes,new Class<?>[]{type(owner)},handler);
    }
}
